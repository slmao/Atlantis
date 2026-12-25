using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Atlantis.Animation.Authoring;

public enum AnimClipOpKind
{
    AddSlice = 0,
    RemoveSlice = 1,
    SetSliceField = 2,
    AddEvent = 3,
    RemoveEvent = 4,
    SetEventField = 5,
    MoveEvent = 6,
    SetLock = 7,
    SetPreviewFps = 8,
    SetLoopDefault = 9,
}

public sealed class AnimClipOperation
{
    public AnimClipOpKind Kind { get; init; }
    public string TargetId { get; init; } = string.Empty;
    public string Field { get; init; } = string.Empty;
    public string? ExpectedValue { get; init; }
    public string? Value { get; init; }
    public float NewTimeSeconds { get; init; }
    public string? NewTrackName { get; init; }
    public AnimClipSliceDoc? Slice { get; init; }
    public AnimClipEventDoc? Event { get; init; }
    public AnimClipLockEntry? Lock { get; init; }
    public bool Unlock { get; init; }

    public static AnimClipOperation AddSlice(AnimClipSliceDoc slice) =>
        new() { Kind = AnimClipOpKind.AddSlice, TargetId = slice.Id, Slice = slice.Clone() };

    public static AnimClipOperation RemoveSlice(string sliceId) =>
        new() { Kind = AnimClipOpKind.RemoveSlice, TargetId = sliceId };

    public static AnimClipOperation SetSliceField(string sliceId, string field, string value, string? expectedValue = null) =>
        new() { Kind = AnimClipOpKind.SetSliceField, TargetId = sliceId, Field = field, Value = value, ExpectedValue = expectedValue };

    public static AnimClipOperation AddEvent(AnimClipEventDoc ev) =>
        new() { Kind = AnimClipOpKind.AddEvent, TargetId = ev.Id, Event = ev.Clone() };

    public static AnimClipOperation RemoveEvent(string eventId) =>
        new() { Kind = AnimClipOpKind.RemoveEvent, TargetId = eventId };

    public static AnimClipOperation SetEventField(string eventId, string field, string value, string? expectedValue = null) =>
        new() { Kind = AnimClipOpKind.SetEventField, TargetId = eventId, Field = field, Value = value, ExpectedValue = expectedValue };

    public static AnimClipOperation MoveEvent(string eventId, float newTimeSeconds, string? newTrackName = null, string? expectedTime = null) =>
        new() { Kind = AnimClipOpKind.MoveEvent, TargetId = eventId, Field = "timeSeconds", NewTimeSeconds = newTimeSeconds, NewTrackName = newTrackName, ExpectedValue = expectedTime };

    public static AnimClipOperation SetLock(AnimClipLockEntry entry, bool unlock = false) =>
        new() { Kind = AnimClipOpKind.SetLock, TargetId = entry.TargetId, Lock = entry.Clone(), Unlock = unlock };

    public static AnimClipOperation SetPreviewFps(float fps, string? expected = null) =>
        new() { Kind = AnimClipOpKind.SetPreviewFps, Field = "previewFps", Value = fps.ToString(CultureInfo.InvariantCulture), ExpectedValue = expected };

    public static AnimClipOperation SetLoopDefault(bool loop, string? expected = null) =>
        new() { Kind = AnimClipOpKind.SetLoopDefault, Field = "loopDefault", Value = loop ? "true" : "false", ExpectedValue = expected };
}

public sealed class AnimClipCommitRequest
{
    public string DocumentId { get; init; } = string.Empty;
    public ulong ExpectedRevision { get; init; }
    public string RequestId { get; init; } = string.Empty;
    public AnimActorKind Actor { get; init; } = AnimActorKind.Human;
    public string Summary { get; init; } = string.Empty;
    public bool AllowInvalidDraft { get; init; }
    public IReadOnlyList<AnimClipOperation> Operations { get; init; } = Array.Empty<AnimClipOperation>();
}

public sealed class AnimClipPreviewFrame
{
    public string ClipId { get; init; } = string.Empty;
    public string? SliceId { get; init; }
    public float RangeStartSeconds { get; init; }
    public float RangeEndSeconds { get; init; }
    public float Seconds { get; init; }
    public float NormalizedTime { get; init; }
    public int FrameIndex { get; init; }
    public float PreviewFps { get; init; }
    public string Readout { get; init; } = string.Empty;
    public IReadOnlyList<AnimClipEventDoc> HighlightedEvents { get; init; } = Array.Empty<AnimClipEventDoc>();
    public IReadOnlyList<AnimClipEventDoc> StepEvents { get; init; } = Array.Empty<AnimClipEventDoc>();
}

// Single-writer Clip Metadata co-authoring session with track-lock enforcement & last-good protection (Spec 0276 A2 / ADR 0313).
public sealed class AnimationClipMetadataSession
{
    private sealed class TxRecord
    {
        public ulong Revision;
        public AnimActorKind Actor;
        public string Summary = string.Empty;
        public bool IsUndone;
        public IReadOnlyList<AnimClipOperation> ForwardOps = Array.Empty<AnimClipOperation>();
        public IReadOnlyList<AnimClipOperation> InverseOps = Array.Empty<AnimClipOperation>();
    }

    private sealed class DocEntry
    {
        public AnimationClipMetadataDocument Document;
        public AnimationClipMetadataDocument? LastGoodDocument;
        public ulong LastGoodRevision;
        public string? FilePath;
        public string? LastSavedDigest;
        public readonly List<TxRecord> History = new();
        public readonly Dictionary<string, (string PayloadHash, AnimCommitResult Receipt)> Receipts = new(StringComparer.Ordinal);

        public DocEntry(AnimationClipMetadataDocument doc, string? filePath, string? digest)
        {
            Document = doc;
            FilePath = filePath;
            LastSavedDigest = digest;
            if (AnimationClipMetadataDocument.Validate(doc).IsValid)
            {
                LastGoodDocument = doc.Clone();
                LastGoodRevision = doc.Revision;
            }
        }
    }

    private sealed class ApplyOutcome
    {
        public AnimationClipMetadataDocument? Candidate;
        public List<AnimDiffEntry> Diffs = new();
        public List<AnimDiagnostic> Diagnostics = new();
        public List<AnimClipOperation> InverseOps = new();
    }

    private readonly Dictionary<string, DocEntry> _docs = new(StringComparer.Ordinal);

    public AnimPolicyMode AiPolicyMode { get; set; } = AnimPolicyMode.ScopedAutoApply;

    public void Open(AnimationClipMetadataDocument doc, string? filePath = null)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (string.IsNullOrWhiteSpace(doc.DocumentId)) throw new ArgumentException("DocumentId is required.", nameof(doc));
        string? digest = (filePath is not null && File.Exists(filePath)) ? ComputeFileDigest(filePath) : null;
        _docs[doc.DocumentId] = new DocEntry(doc.Clone(), filePath, digest);
    }

    public AnimationClipMetadataDocument OpenFile(string filePath)
    {
        string text = File.ReadAllText(filePath, Encoding.UTF8);
        AnimationClipMetadataDocument doc = AnimationClipMetadataDocument.Deserialize(text);
        if (string.IsNullOrWhiteSpace(doc.DocumentId)) doc.DocumentId = Path.GetFileName(filePath);
        _docs[doc.DocumentId] = new DocEntry(doc, filePath, ComputeStringDigest(text));
        return doc.Clone();
    }

    public IReadOnlyList<string> ListDocumentIds() =>
        _docs.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();

    public AnimationClipMetadataDocument? Read(string documentId) =>
        _docs.TryGetValue(documentId, out DocEntry? e) ? e.Document.Clone() : null;

    public AnimationClipMetadataDocument? ReadLastGood(string documentId) =>
        _docs.TryGetValue(documentId, out DocEntry? e) ? e.LastGoodDocument?.Clone() : null;

    public ulong GetLastGoodRevision(string documentId) =>
        _docs.TryGetValue(documentId, out DocEntry? e) ? e.LastGoodRevision : 0UL;

    public string? GetBackingPath(string documentId) =>
        _docs.TryGetValue(documentId, out DocEntry? e) ? e.FilePath : null;

    public int GetUndoCount(string documentId) =>
        _docs.TryGetValue(documentId, out DocEntry? e) ? e.History.Count(static h => !h.IsUndone) : 0;

    public int GetRedoCount(string documentId) =>
        _docs.TryGetValue(documentId, out DocEntry? e) ? e.History.Count(static h => h.IsUndone) : 0;

    public AnimClipValidationReport Validate(string documentId)
    {
        if (!_docs.TryGetValue(documentId, out DocEntry? e))
        {
            return new AnimClipValidationReport
            {
                Errors = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, documentId, Message: $"Clip metadata '{documentId}' is not open.") },
            };
        }
        return AnimationClipMetadataDocument.Validate(e.Document);
    }

    public AnimPreviewResult PreviewDiff(AnimClipCommitRequest req)
    {
        if (!_docs.TryGetValue(req.DocumentId, out DocEntry? e))
        {
            return new AnimPreviewResult
            {
                Ok = false,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, req.DocumentId, Message: $"Clip metadata '{req.DocumentId}' is not open.") },
            };
        }
        if (req.ExpectedRevision != e.Document.Revision)
        {
            return new AnimPreviewResult
            {
                Ok = false,
                CurrentRevision = e.Document.Revision,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.StaleRevision, req.DocumentId, "revision",
                        Expected: req.ExpectedRevision.ToString(CultureInfo.InvariantCulture),
                        Actual: e.Document.Revision.ToString(CultureInfo.InvariantCulture),
                        Message: $"Expected revision {req.ExpectedRevision}, current is {e.Document.Revision}."),
                },
            };
        }

        ApplyOutcome o = ApplyOperationsToClone(e.Document, req.Operations, req.Actor, req.AllowInvalidDraft);
        return new AnimPreviewResult
        {
            Ok = o.Diagnostics.Count == 0,
            CurrentRevision = e.Document.Revision,
            CandidateSemanticHash = o.Candidate?.ComputeSemanticHash() ?? string.Empty,
            Diffs = o.Diffs,
            Diagnostics = o.Diagnostics,
        };
    }

    public AnimCommitResult Commit(AnimClipCommitRequest req)
    {
        if (!_docs.TryGetValue(req.DocumentId, out DocEntry? e))
        {
            return new AnimCommitResult
            {
                Ok = false, RequestId = req.RequestId, Actor = req.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, req.DocumentId, Message: $"Clip metadata '{req.DocumentId}' is not open.") },
            };
        }
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = e.Document.Revision, Actor = req.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ValidationFailed, req.DocumentId, "requestId", Message: "requestId is required.") },
            };
        }

        string payloadHash = ComputePayloadHash(req);
        if (e.Receipts.TryGetValue(req.RequestId, out var existing))
        {
            if (string.Equals(existing.PayloadHash, payloadHash, StringComparison.Ordinal))
            {
                return new AnimCommitResult
                {
                    Ok = existing.Receipt.Ok, Replayed = true, Revision = existing.Receipt.Revision,
                    RequestId = existing.Receipt.RequestId, Actor = existing.Receipt.Actor,
                    SemanticHash = existing.Receipt.SemanticHash, Diffs = existing.Receipt.Diffs,
                    Diagnostics = existing.Receipt.Diagnostics,
                };
            }
            return new AnimCommitResult
            {
                Ok = false, Revision = e.Document.Revision, RequestId = req.RequestId, Actor = req.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.RequestIdConflict, req.DocumentId, "requestId", Message: $"requestId '{req.RequestId}' conflicts with prior payload.") },
            };
        }

        if (req.Actor == AnimActorKind.Ai && AiPolicyMode != AnimPolicyMode.ScopedAutoApply)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = e.Document.Revision, RequestId = req.RequestId, Actor = req.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ScopeDenied, req.DocumentId, "policy", Message: $"AI commit denied under policy mode {AiPolicyMode}.") },
            };
        }

        if (req.ExpectedRevision != e.Document.Revision)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = e.Document.Revision, RequestId = req.RequestId, Actor = req.Actor,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.StaleRevision, req.DocumentId, "revision",
                        Expected: req.ExpectedRevision.ToString(CultureInfo.InvariantCulture),
                        Actual: e.Document.Revision.ToString(CultureInfo.InvariantCulture),
                        Message: $"Expected revision {req.ExpectedRevision}, current is {e.Document.Revision}."),
                },
            };
        }

        ApplyOutcome o = ApplyOperationsToClone(e.Document, req.Operations, req.Actor, req.AllowInvalidDraft);
        if (o.Diagnostics.Count > 0 || o.Candidate is null)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = e.Document.Revision, RequestId = req.RequestId, Actor = req.Actor,
                Diagnostics = o.Diagnostics,
            };
        }

        o.Candidate.Revision = e.Document.Revision + 1UL;
        e.Document = o.Candidate;
        if (AnimationClipMetadataDocument.Validate(e.Document).IsValid)
        {
            e.LastGoodDocument = e.Document.Clone();
            e.LastGoodRevision = e.Document.Revision;
        }

        // Discard undone future entries on new forward commit.
        e.History.RemoveAll(static h => h.IsUndone);
        o.InverseOps.Reverse();
        e.History.Add(new TxRecord
        {
            Revision = e.Document.Revision,
            Actor = req.Actor,
            Summary = req.Summary,
            ForwardOps = req.Operations.ToArray(),
            InverseOps = o.InverseOps.ToArray(),
        });

        var receipt = new AnimCommitResult
        {
            Ok = true, Replayed = false, Revision = e.Document.Revision, RequestId = req.RequestId,
            Actor = req.Actor, SemanticHash = e.Document.ComputeSemanticHash(), Diffs = o.Diffs,
        };
        e.Receipts[req.RequestId] = (payloadHash, receipt);
        return receipt;
    }

    public AnimCommitResult Undo(string documentId, AnimActorKind actor = AnimActorKind.Human, bool allowAiUndoHuman = false)
    {
        if (!_docs.TryGetValue(documentId, out DocEntry? e))
        {
            return new AnimCommitResult { Ok = false, Actor = actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, documentId, Message: "Document not open.") } };
        }
        if (actor == AnimActorKind.Ai && AiPolicyMode != AnimPolicyMode.ScopedAutoApply)
            return new AnimCommitResult { Ok = false, Revision = e.Document.Revision, Actor = actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ScopeDenied, documentId, "policy", Message: $"AI undo denied under policy mode {AiPolicyMode}.") } };
        TxRecord? tx = e.History.LastOrDefault(static h => !h.IsUndone);
        if (tx is null)
        {
            return new AnimCommitResult { Ok = false, Revision = e.Document.Revision, Actor = actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.NothingToUndo, documentId, Message: "Nothing to undo.") } };
        }
        if (actor == AnimActorKind.Ai && tx.Actor == AnimActorKind.Human && !allowAiUndoHuman)
            return new AnimCommitResult { Ok = false, Revision = e.Document.Revision, Actor = actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ScopeDenied, documentId, "actor", Message: "AI cannot undo a Human clip transaction.") } };
        ApplyOutcome o = ApplyOperationsToClone(e.Document, tx.InverseOps, AnimActorKind.Human, allowInvalidDraft: true);
        if (o.Candidate is null)
        {
            return new AnimCommitResult { Ok = false, Revision = e.Document.Revision, Actor = actor, Diagnostics = o.Diagnostics };
        }
        tx.IsUndone = true;
        o.Candidate.Revision = e.Document.Revision + 1UL;
        e.Document = o.Candidate;
        if (AnimationClipMetadataDocument.Validate(e.Document).IsValid)
        {
            e.LastGoodDocument = e.Document.Clone();
            e.LastGoodRevision = e.Document.Revision;
        }
        return new AnimCommitResult { Ok = true, Revision = e.Document.Revision, Actor = actor, SemanticHash = e.Document.ComputeSemanticHash(), Diffs = o.Diffs };
    }

    public AnimCommitResult Redo(string documentId, AnimActorKind actor = AnimActorKind.Human, bool allowAiUndoHuman = false)
    {
        if (!_docs.TryGetValue(documentId, out DocEntry? e))
        {
            return new AnimCommitResult { Ok = false, Actor = actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, documentId, Message: "Document not open.") } };
        }
        if (actor == AnimActorKind.Ai && AiPolicyMode != AnimPolicyMode.ScopedAutoApply)
            return new AnimCommitResult { Ok = false, Revision = e.Document.Revision, Actor = actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ScopeDenied, documentId, "policy", Message: $"AI redo denied under policy mode {AiPolicyMode}.") } };
        TxRecord? tx = e.History.FirstOrDefault(static h => h.IsUndone);
        if (tx is null)
        {
            return new AnimCommitResult { Ok = false, Revision = e.Document.Revision, Actor = actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.NothingToRedo, documentId, Message: "Nothing to redo.") } };
        }
        if (actor == AnimActorKind.Ai && tx.Actor == AnimActorKind.Human && !allowAiUndoHuman)
            return new AnimCommitResult { Ok = false, Revision = e.Document.Revision, Actor = actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ScopeDenied, documentId, "actor", Message: "AI cannot redo a Human clip transaction.") } };
        ApplyOutcome o = ApplyOperationsToClone(e.Document, tx.ForwardOps, AnimActorKind.Human, allowInvalidDraft: true);
        if (o.Candidate is null)
        {
            return new AnimCommitResult { Ok = false, Revision = e.Document.Revision, Actor = actor, Diagnostics = o.Diagnostics };
        }
        tx.IsUndone = false;
        o.Candidate.Revision = e.Document.Revision + 1UL;
        e.Document = o.Candidate;
        if (AnimationClipMetadataDocument.Validate(e.Document).IsValid)
        {
            e.LastGoodDocument = e.Document.Clone();
            e.LastGoodRevision = e.Document.Revision;
        }
        return new AnimCommitResult { Ok = true, Revision = e.Document.Revision, Actor = actor, SemanticHash = e.Document.ComputeSemanticHash(), Diffs = o.Diffs };
    }

    // Validates and updates LastGoodDocument; refuses invalid drafts while preserving LastGoodDocument intact (Spec 0276 A2 R3).
    public bool TryApplyPublish(string documentId, out AnimClipValidationReport report)
    {
        report = Validate(documentId);
        if (!report.IsValid || !_docs.TryGetValue(documentId, out DocEntry? e)) return false;
        e.LastGoodDocument = e.Document.Clone();
        e.LastGoodRevision = e.Document.Revision;
        return true;
    }

    public AnimSaveResult Save(string documentId, string? path = null, bool forceOverwrite = false, bool allowInvalidDraft = false)
    {
        if (!_docs.TryGetValue(documentId, out DocEntry? e))
        {
            return new AnimSaveResult { Ok = false, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, documentId, Message: "Document not open.") } };
        }
        string? targetPath = string.IsNullOrWhiteSpace(path) ? e.FilePath : path;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return new AnimSaveResult { Ok = false, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.IoError, documentId, "path", Message: "Save path is required.") } };
        }
        AnimClipValidationReport validation = AnimationClipMetadataDocument.Validate(e.Document);
        if (!allowInvalidDraft && !validation.IsValid)
        {
            return new AnimSaveResult { Ok = false, Path = targetPath, Diagnostics = validation.Errors };
        }
        if (!forceOverwrite && File.Exists(targetPath) && e.LastSavedDigest is not null)
        {
            string diskDigest = ComputeFileDigest(targetPath);
            if (!string.Equals(diskDigest, e.LastSavedDigest, StringComparison.Ordinal))
            {
                return new AnimSaveResult
                {
                    Ok = false,
                    Path = targetPath,
                    Diagnostics = new[]
                    {
                        new AnimDiagnostic(AnimErrorCode.DiskModifiedExternally, documentId, "file",
                            Expected: e.LastSavedDigest, Actual: diskDigest,
                            Suggestion: "Reload from disk or pass forceOverwrite=true.",
                            Message: $"File '{targetPath}' was modified externally."),
                    },
                };
            }
        }

        string serialized = e.Document.Serialize();
        string? dir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, serialized, new UTF8Encoding(false));
        File.Move(tmp, targetPath, overwrite: true);

        string digest = ComputeStringDigest(serialized);
        e.FilePath = targetPath;
        e.LastSavedDigest = digest;
        if (validation.IsValid)
        {
            e.LastGoodDocument = e.Document.Clone();
            e.LastGoodRevision = e.Document.Revision;
        }
        return new AnimSaveResult { Ok = true, Path = targetPath, SavedRevision = e.Document.Revision, FileDigest = digest };
    }

    // Pure read-only preview time + event sequence query shared by Human GUI scrub and Agent verification (zero side effects).
    public static AnimClipPreviewFrame EvaluatePreviewFrame(
        AnimationClipMetadataDocument doc,
        float absoluteTimeSeconds,
        float? previousTimeSeconds = null,
        string? sliceId = null,
        bool? loopingOverride = null)
    {
        float start = 0.0f;
        float end = MathF.Max(0.0f, doc.SourceDurationSeconds);
        bool loop = loopingOverride ?? doc.LoopDefault;
        if (!string.IsNullOrWhiteSpace(sliceId))
        {
            AnimClipSliceDoc? sl = doc.Slices.Find(s => string.Equals(s.Id, sliceId, StringComparison.Ordinal));
            if (sl is not null)
            {
                start = Math.Clamp(sl.StartSeconds, 0.0f, end);
                end = Math.Clamp(sl.EndSeconds, start, end);
                loop = loopingOverride ?? sl.Loop;
            }
        }

        float span = end - start;
        float sampled = WrapInRange(absoluteTimeSeconds, start, end, loop);
        float fps = doc.PreviewFps > 0.0f ? doc.PreviewFps : 30.0f;
        float highlightTol = 0.5f / fps;

        List<AnimClipEventDoc> sorted = doc.Events
            .Where(e => e.TimeSeconds >= start - 1e-5f && e.TimeSeconds <= end + 1e-5f)
            .OrderBy(static e => e.TimeSeconds)
            .ThenBy(static e => e.TrackName, StringComparer.Ordinal)
            .ThenBy(static e => e.EventId)
            .ThenBy(static e => e.Id, StringComparer.Ordinal)
            .Select(static e => e.Clone())
            .ToList();

        List<AnimClipEventDoc> highlighted = sorted
            .Where(e => MathF.Abs(e.TimeSeconds - sampled) <= highlightTol)
            .ToList();

        var stepEvents = new List<AnimClipEventDoc>();
        if (previousTimeSeconds.HasValue && span > 1e-6f)
        {
            float prev = WrapInRange(previousTimeSeconds.Value, start, end, loop);
            float dt = absoluteTimeSeconds - previousTimeSeconds.Value;
            if (dt > 0.0f)
            {
                if (!loop || dt < span)
                {
                    if (sampled >= prev)
                    {
                        stepEvents.AddRange(sorted.Where(e => e.TimeSeconds > prev + 1e-6f && e.TimeSeconds <= sampled + 1e-6f));
                    }
                    else
                    {
                        stepEvents.AddRange(sorted.Where(e => e.TimeSeconds > prev + 1e-6f && e.TimeSeconds <= end + 1e-6f));
                        stepEvents.AddRange(sorted.Where(e => e.TimeSeconds >= start - 1e-6f && e.TimeSeconds <= sampled + 1e-6f));
                    }
                }
                else
                {
                    int fullLoops = (int)MathF.Floor(dt / span);
                    stepEvents.AddRange(sorted.Where(e => e.TimeSeconds > prev + 1e-6f && e.TimeSeconds <= end + 1e-6f));
                    for (int k = 1; k < fullLoops; ++k) stepEvents.AddRange(sorted);
                    stepEvents.AddRange(sorted.Where(e => e.TimeSeconds >= start - 1e-6f && e.TimeSeconds <= sampled + 1e-6f));
                }
            }
        }

        return new AnimClipPreviewFrame
        {
            ClipId = doc.ClipId,
            SliceId = sliceId,
            RangeStartSeconds = start,
            RangeEndSeconds = end,
            Seconds = sampled,
            NormalizedTime = AnimationClipMetadataDocument.SecondsToNormalized(sampled, start, end),
            FrameIndex = AnimationClipMetadataDocument.SecondsToFrame(sampled, fps),
            PreviewFps = fps,
            Readout = AnimationClipMetadataDocument.FormatTimeReadout(sampled, start, end, fps),
            HighlightedEvents = highlighted,
            StepEvents = stepEvents,
        };
    }

    private static float WrapInRange(float t, float start, float end, bool loop)
    {
        float span = end - start;
        if (span <= 1e-6f || !float.IsFinite(t)) return start;
        if (!loop) return Math.Clamp(t, start, end);
        float rel = (t - start) % span;
        if (rel < 0.0f) rel += span;
        return start + rel;
    }

    private static ApplyOutcome ApplyOperationsToClone(
        AnimationClipMetadataDocument source, IReadOnlyList<AnimClipOperation> ops, AnimActorKind actor, bool allowInvalidDraft)
    {
        var o = new ApplyOutcome();
        AnimationClipMetadataDocument clone = source.Clone();
        foreach (AnimClipOperation op in ops)
        {
            if (!ApplyOne(clone, op, actor, o)) return o;
        }
        if (!allowInvalidDraft)
        {
            AnimClipValidationReport report = AnimationClipMetadataDocument.Validate(clone);
            if (!report.IsValid)
            {
                o.Diagnostics.AddRange(report.Errors);
                return o;
            }
        }
        o.Candidate = clone;
        return o;
    }

    private static bool ApplyOne(AnimationClipMetadataDocument doc, AnimClipOperation op, AnimActorKind actor, ApplyOutcome o)
    {
        if (actor == AnimActorKind.Ai && op.Kind != AnimClipOpKind.SetLock &&
            doc.Locks.Any(static l => l.TargetKind == AnimClipLockTargetKind.Clip))
        {
            return Fail(o, AnimErrorCode.TargetLocked, doc.DocumentId, "clip", "Clip metadata is locked by Human.");
        }

        switch (op.Kind)
        {
            case AnimClipOpKind.AddSlice:
            {
                if (op.Slice is null || string.IsNullOrWhiteSpace(op.Slice.Id))
                    return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, "slice", "Slice definition required.");
                if (doc.Slices.Any(s => string.Equals(s.Id, op.Slice.Id, StringComparison.Ordinal)))
                    return Fail(o, AnimErrorCode.DuplicateId, op.Slice.Id, "id", $"Slice '{op.Slice.Id}' already exists.");
                doc.Slices.Add(op.Slice.Clone());
                o.Diffs.Add(new AnimDiffEntry(op.Slice.Id, "slice", "add", null, op.Slice.Name));
                o.InverseOps.Add(AnimClipOperation.RemoveSlice(op.Slice.Id));
                return true;
            }
            case AnimClipOpKind.RemoveSlice:
            {
                if (!CheckSliceLock(doc, actor, op.TargetId, o)) return false;
                int idx = doc.Slices.FindIndex(s => string.Equals(s.Id, op.TargetId, StringComparison.Ordinal));
                if (idx < 0) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, "slice", $"Slice '{op.TargetId}' not found.");
                AnimClipSliceDoc removed = doc.Slices[idx];
                doc.Slices.RemoveAt(idx);
                o.Diffs.Add(new AnimDiffEntry(removed.Id, "slice", "remove", removed.Name, null));
                o.InverseOps.Add(AnimClipOperation.AddSlice(removed));
                return true;
            }
            case AnimClipOpKind.SetSliceField:
            {
                if (!CheckSliceLock(doc, actor, op.TargetId, o)) return false;
                AnimClipSliceDoc? s = doc.Slices.Find(x => string.Equals(x.Id, op.TargetId, StringComparison.Ordinal));
                if (s is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, op.Field, $"Slice '{op.TargetId}' not found.");
                return SetSliceFieldCore(s, op, o);
            }
            case AnimClipOpKind.AddEvent:
            {
                if (op.Event is null || string.IsNullOrWhiteSpace(op.Event.Id))
                    return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, "event", "Event definition required.");
                if (!CheckTrackLock(doc, actor, op.Event.TrackName, op.Event.Id, o)) return false;
                if (doc.Events.Any(e => string.Equals(e.Id, op.Event.Id, StringComparison.Ordinal)))
                    return Fail(o, AnimErrorCode.DuplicateId, op.Event.Id, "id", $"Event '{op.Event.Id}' already exists.");
                doc.Events.Add(op.Event.Clone());
                o.Diffs.Add(new AnimDiffEntry(op.Event.Id, "event", "add", null, FormatFloat(op.Event.TimeSeconds)));
                o.InverseOps.Add(AnimClipOperation.RemoveEvent(op.Event.Id));
                return true;
            }
            case AnimClipOpKind.RemoveEvent:
            {
                int idx = doc.Events.FindIndex(e => string.Equals(e.Id, op.TargetId, StringComparison.Ordinal));
                if (idx < 0) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, "event", $"Event '{op.TargetId}' not found.");
                AnimClipEventDoc removed = doc.Events[idx];
                if (!CheckTrackLock(doc, actor, removed.TrackName, removed.Id, o)) return false;
                doc.Events.RemoveAt(idx);
                o.Diffs.Add(new AnimDiffEntry(removed.Id, "event", "remove", FormatFloat(removed.TimeSeconds), null));
                o.InverseOps.Add(AnimClipOperation.AddEvent(removed));
                return true;
            }
            case AnimClipOpKind.SetEventField:
            {
                AnimClipEventDoc? e = doc.Events.Find(x => string.Equals(x.Id, op.TargetId, StringComparison.Ordinal));
                if (e is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, op.Field, $"Event '{op.TargetId}' not found.");
                if (!CheckTrackLock(doc, actor, e.TrackName, e.Id, o)) return false;
                if (op.Field == "trackName" && !CheckTrackLock(doc, actor, op.Value ?? string.Empty, e.Id, o)) return false;
                return SetEventFieldCore(e, op, o);
            }
            case AnimClipOpKind.MoveEvent:
            {
                AnimClipEventDoc? e = doc.Events.Find(x => string.Equals(x.Id, op.TargetId, StringComparison.Ordinal));
                if (e is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, "timeSeconds", $"Event '{op.TargetId}' not found.");
                if (!CheckTrackLock(doc, actor, e.TrackName, e.Id, o)) return false;
                string dstTrack = string.IsNullOrWhiteSpace(op.NewTrackName) ? e.TrackName : op.NewTrackName;
                if (!CheckTrackLock(doc, actor, dstTrack, e.Id, o)) return false;
                if (!CheckExpectedFloat(op.ExpectedValue, e.TimeSeconds, e.Id, "timeSeconds", o)) return false;
                float oldTime = e.TimeSeconds;
                string oldTrack = e.TrackName;
                e.TimeSeconds = op.NewTimeSeconds;
                e.TrackName = dstTrack;
                o.Diffs.Add(new AnimDiffEntry(e.Id, "event", "move", $"{oldTrack}@{FormatFloat(oldTime)}", $"{dstTrack}@{FormatFloat(e.TimeSeconds)}"));
                o.InverseOps.Add(AnimClipOperation.MoveEvent(e.Id, oldTime, oldTrack));
                return true;
            }
            case AnimClipOpKind.SetLock:
            {
                if (actor == AnimActorKind.Ai)
                    return Fail(o, AnimErrorCode.ScopeDenied, op.TargetId, "locks", "AI actors cannot modify human track locks.");
                if (op.Lock is null) return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, "locks", "Lock entry required.");
                int idx = doc.Locks.FindIndex(l => l.TargetKind == op.Lock.TargetKind &&
                    string.Equals(l.TargetId, op.Lock.TargetId, StringComparison.Ordinal) &&
                    string.Equals(l.TrackName, op.Lock.TrackName, StringComparison.Ordinal));
                if (op.Unlock)
                {
                    if (idx >= 0)
                    {
                        AnimClipLockEntry prev = doc.Locks[idx];
                        doc.Locks.RemoveAt(idx);
                        o.Diffs.Add(new AnimDiffEntry(prev.TrackName ?? prev.TargetId, "lock", prev.TargetKind.ToString(), "locked", "unlocked"));
                        o.InverseOps.Add(AnimClipOperation.SetLock(prev, unlock: false));
                    }
                }
                else if (idx < 0)
                {
                    doc.Locks.Add(op.Lock.Clone());
                    o.Diffs.Add(new AnimDiffEntry(op.Lock.TrackName ?? op.Lock.TargetId, "lock", op.Lock.TargetKind.ToString(), "unlocked", "locked"));
                    o.InverseOps.Add(AnimClipOperation.SetLock(op.Lock, unlock: true));
                }
                return true;
            }
            case AnimClipOpKind.SetPreviewFps:
            {
                float oldFps = doc.PreviewFps;
                if (!CheckExpectedFloat(op.ExpectedValue, oldFps, doc.DocumentId, "previewFps", o)) return false;
                if (!float.TryParse(op.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float fps))
                    return Fail(o, AnimErrorCode.ValidationFailed, doc.DocumentId, "previewFps", $"Invalid float '{op.Value}'.");
                doc.PreviewFps = fps;
                o.Diffs.Add(new AnimDiffEntry(doc.DocumentId, "clip", "previewFps", FormatFloat(oldFps), FormatFloat(fps)));
                o.InverseOps.Add(AnimClipOperation.SetPreviewFps(oldFps));
                return true;
            }
            case AnimClipOpKind.SetLoopDefault:
            {
                bool oldLoop = doc.LoopDefault;
                if (op.ExpectedValue is not null && !string.Equals(op.ExpectedValue, oldLoop ? "true" : "false", StringComparison.Ordinal))
                    return Fail(o, AnimErrorCode.PreconditionMismatch, doc.DocumentId, "loopDefault", "Expected loopDefault mismatch.");
                if (!bool.TryParse(op.Value, out bool lv))
                    return Fail(o, AnimErrorCode.ValidationFailed, doc.DocumentId, "loopDefault", $"Invalid bool '{op.Value}'.");
                doc.LoopDefault = lv;
                o.Diffs.Add(new AnimDiffEntry(doc.DocumentId, "clip", "loopDefault", oldLoop ? "true" : "false", lv ? "true" : "false"));
                o.InverseOps.Add(AnimClipOperation.SetLoopDefault(oldLoop));
                return true;
            }
            default:
                return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, op.Field, $"Unsupported op '{op.Kind}'.");
        }
    }

    private static bool SetSliceFieldCore(AnimClipSliceDoc s, AnimClipOperation op, ApplyOutcome o)
    {
        string oldVal;
        switch (op.Field)
        {
            case "name":
                oldVal = s.Name;
                if (!CheckExpected(op.ExpectedValue, oldVal, s.Id, op.Field, o)) return false;
                s.Name = op.Value ?? string.Empty;
                break;
            case "startSeconds":
                oldVal = FormatFloat(s.StartSeconds);
                if (!CheckExpectedFloat(op.ExpectedValue, s.StartSeconds, s.Id, op.Field, o)) return false;
                if (!float.TryParse(op.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float st))
                    return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Invalid float '{op.Value}'.");
                s.StartSeconds = st;
                break;
            case "endSeconds":
                oldVal = FormatFloat(s.EndSeconds);
                if (!CheckExpectedFloat(op.ExpectedValue, s.EndSeconds, s.Id, op.Field, o)) return false;
                if (!float.TryParse(op.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float en))
                    return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Invalid float '{op.Value}'.");
                s.EndSeconds = en;
                break;
            case "loop":
                oldVal = s.Loop ? "true" : "false";
                if (!CheckExpected(op.ExpectedValue, oldVal, s.Id, op.Field, o)) return false;
                if (!bool.TryParse(op.Value, out bool lp))
                    return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Invalid bool '{op.Value}'.");
                s.Loop = lp;
                break;
            case "previewSpeed":
                oldVal = FormatFloat(s.PreviewSpeed);
                if (!CheckExpectedFloat(op.ExpectedValue, s.PreviewSpeed, s.Id, op.Field, o)) return false;
                if (!float.TryParse(op.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float sp))
                    return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Invalid float '{op.Value}'.");
                s.PreviewSpeed = sp;
                break;
            default:
                return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Unknown slice field '{op.Field}'.");
        }
        o.Diffs.Add(new AnimDiffEntry(s.Id, "slice", op.Field, oldVal, op.Value));
        o.InverseOps.Add(AnimClipOperation.SetSliceField(s.Id, op.Field, oldVal));
        return true;
    }

    private static bool SetEventFieldCore(AnimClipEventDoc e, AnimClipOperation op, ApplyOutcome o)
    {
        string oldVal;
        switch (op.Field)
        {
            case "trackName":
                oldVal = e.TrackName;
                if (!CheckExpected(op.ExpectedValue, oldVal, e.Id, op.Field, o)) return false;
                e.TrackName = op.Value ?? string.Empty;
                break;
            case "name":
                oldVal = e.Name;
                if (!CheckExpected(op.ExpectedValue, oldVal, e.Id, op.Field, o)) return false;
                e.Name = op.Value ?? string.Empty;
                break;
            case "timeSeconds":
                oldVal = FormatFloat(e.TimeSeconds);
                if (!CheckExpectedFloat(op.ExpectedValue, e.TimeSeconds, e.Id, op.Field, o)) return false;
                if (!float.TryParse(op.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float ts))
                    return Fail(o, AnimErrorCode.ValidationFailed, e.Id, op.Field, $"Invalid float '{op.Value}'.");
                e.TimeSeconds = ts;
                break;
            case "eventId":
                oldVal = e.EventId.ToString(CultureInfo.InvariantCulture);
                if (!CheckExpected(op.ExpectedValue, oldVal, e.Id, op.Field, o)) return false;
                if (!int.TryParse(op.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int eid))
                    return Fail(o, AnimErrorCode.ValidationFailed, e.Id, op.Field, $"Invalid int '{op.Value}'.");
                e.EventId = eid;
                break;
            case "payload":
                oldVal = e.Payload.ToString(CultureInfo.InvariantCulture);
                if (!CheckExpected(op.ExpectedValue, oldVal, e.Id, op.Field, o)) return false;
                if (!int.TryParse(op.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pl))
                    return Fail(o, AnimErrorCode.ValidationFailed, e.Id, op.Field, $"Invalid int '{op.Value}'.");
                e.Payload = pl;
                break;
            default:
                return Fail(o, AnimErrorCode.ValidationFailed, e.Id, op.Field, $"Unknown event field '{op.Field}'.");
        }
        o.Diffs.Add(new AnimDiffEntry(e.Id, "event", op.Field, oldVal, op.Value));
        o.InverseOps.Add(AnimClipOperation.SetEventField(e.Id, op.Field, oldVal));
        return true;
    }

    private static bool CheckSliceLock(AnimationClipMetadataDocument doc, AnimActorKind actor, string sliceId, ApplyOutcome o)
    {
        if (actor == AnimActorKind.Human) return true;
        AnimClipLockEntry? lockEntry = doc.Locks.Find(l =>
            l.TargetKind == AnimClipLockTargetKind.Slice && string.Equals(l.TargetId, sliceId, StringComparison.Ordinal));
        if (lockEntry is null) return true;
        o.Diagnostics.Add(new AnimDiagnostic(AnimErrorCode.TargetLocked, sliceId, "slice",
            Suggestion: "Ask human to unlock slice before modifying it.",
            Message: $"Slice '{sliceId}' is locked by {lockEntry.Owner}: {lockEntry.Reason}"));
        return false;
    }

    private static bool CheckTrackLock(AnimationClipMetadataDocument doc, AnimActorKind actor, string trackName, string objectId, ApplyOutcome o)
    {
        if (actor == AnimActorKind.Human) return true;
        AnimClipLockEntry? lockEntry = doc.Locks.Find(l =>
            l.TargetKind == AnimClipLockTargetKind.EventTrack &&
            (l.TrackName is null || string.Equals(l.TrackName, trackName, StringComparison.Ordinal)));
        if (lockEntry is null) return true;
        o.Diagnostics.Add(new AnimDiagnostic(AnimErrorCode.TargetLocked, objectId, trackName,
            Suggestion: "Do not modify human-locked event tracks; target an unlocked track or ask human to unlock.",
            Message: $"Event track '{trackName}' is locked by {lockEntry.Owner}: {lockEntry.Reason}"));
        return false;
    }

    private static bool CheckExpected(string? expected, string actual, string objectId, string field, ApplyOutcome o)
    {
        if (expected is null || string.Equals(expected, actual, StringComparison.Ordinal)) return true;
        o.Diagnostics.Add(new AnimDiagnostic(AnimErrorCode.PreconditionMismatch, objectId, field, Expected: expected, Actual: actual,
            Message: $"Expected '{expected}' on '{objectId}.{field}', actual '{actual}'."));
        return false;
    }

    private static bool CheckExpectedFloat(string? expected, float actual, string objectId, string field, ApplyOutcome o)
    {
        if (expected is null) return true;
        if (float.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out float expF) && MathF.Abs(expF - actual) <= 1e-5f)
            return true;
        o.Diagnostics.Add(new AnimDiagnostic(AnimErrorCode.PreconditionMismatch, objectId, field, Expected: expected, Actual: FormatFloat(actual),
            Message: $"Expected {expected} on '{objectId}.{field}', actual {FormatFloat(actual)}."));
        return false;
    }

    private static bool Fail(ApplyOutcome o, AnimErrorCode code, string objectId, string field, string msg)
    {
        o.Diagnostics.Add(new AnimDiagnostic(code, objectId, field, Message: msg));
        return false;
    }

    private static string FormatFloat(float v) => v.ToString(CultureInfo.InvariantCulture);

    private static string ComputePayloadHash(AnimClipCommitRequest req) =>
        ComputeStringDigest(JsonSerializer.Serialize(new { req.DocumentId, req.Actor, req.Summary, req.AllowInvalidDraft, req.Operations },
            AnimationClipMetadataDocument.JsonOptions));

    private static string ComputeFileDigest(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static string ComputeStringDigest(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

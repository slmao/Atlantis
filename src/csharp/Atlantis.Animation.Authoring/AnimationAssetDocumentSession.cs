using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Atlantis.Animation.Authoring;

public enum AnimAssetDocKind
{
    Binding = 0,
    Override = 1,
}

public enum AnimAssetOpKind
{
    SetControllerId = 0,
    SetOverrideMapId = 1,
    SetSkeletonSignature = 2,
    SetEntityGuid = 3,
    SetPartEntityGuids = 4,
    SetDefaultParam = 5,
    RemoveDefaultParam = 6,
    SetBaseControllerId = 7,
    UpsertOverrideEntry = 8,
    RemoveOverrideEntry = 9,
    ReplaceJson = 10,
}

public sealed class AnimAssetOperation
{
    public AnimAssetOpKind Kind { get; init; }
    public string Field { get; init; } = string.Empty;
    public string? Value { get; init; }
    public string? ExpectedValue { get; init; }
    public string? ParamKind { get; init; }
    public List<string>? PartEntityGuids { get; init; }
    public AnimClipOverrideEntry? OverrideEntry { get; init; }

    public static AnimAssetOperation SetControllerId(string controllerId, string? expected = null) =>
        new() { Kind = AnimAssetOpKind.SetControllerId, Field = "controllerId", Value = controllerId, ExpectedValue = expected };

    public static AnimAssetOperation SetOverrideMapId(string overrideMapId, string? expected = null) =>
        new() { Kind = AnimAssetOpKind.SetOverrideMapId, Field = "overrideMapId", Value = overrideMapId, ExpectedValue = expected };

    public static AnimAssetOperation SetSkeletonSignature(string sig, string? expected = null) =>
        new() { Kind = AnimAssetOpKind.SetSkeletonSignature, Field = "skeletonSignature", Value = sig, ExpectedValue = expected };

    public static AnimAssetOperation SetPartEntityGuids(IReadOnlyList<string> parts) =>
        new() { Kind = AnimAssetOpKind.SetPartEntityGuids, Field = "partEntityGuids", PartEntityGuids = parts.ToList() };

    public static AnimAssetOperation SetDefaultParam(string paramName, string paramKind, string value) =>
        new() { Kind = AnimAssetOpKind.SetDefaultParam, Field = paramName, ParamKind = paramKind, Value = value };

    public static AnimAssetOperation UpsertOverrideEntry(AnimClipOverrideEntry entry) =>
        new() { Kind = AnimAssetOpKind.UpsertOverrideEntry, Field = entry.StateId, OverrideEntry = entry.Clone() };

    public static AnimAssetOperation RemoveOverrideEntry(string stateOrSourceClipId) =>
        new() { Kind = AnimAssetOpKind.RemoveOverrideEntry, Field = stateOrSourceClipId };
}

public sealed class AnimAssetCommitRequest
{
    public string DocumentId { get; init; } = string.Empty;
    public AnimAssetDocKind Kind { get; init; } = AnimAssetDocKind.Binding;
    public ulong ExpectedRevision { get; init; }
    public string RequestId { get; init; } = string.Empty;
    public AnimActorKind Actor { get; init; } = AnimActorKind.Human;
    public string Summary { get; init; } = string.Empty;
    public IReadOnlyList<AnimAssetOperation> Operations { get; init; } = Array.Empty<AnimAssetOperation>();
}

public sealed class AnimAssetUndoRequest
{
    public string DocumentId { get; init; } = string.Empty;
    public AnimAssetDocKind Kind { get; init; } = AnimAssetDocKind.Binding;
    public ulong ExpectedRevision { get; init; }
    public string RequestId { get; init; } = string.Empty;
    public AnimActorKind Actor { get; init; } = AnimActorKind.Human;
    public ulong? TargetRevision { get; init; }
    public AnimActorKind? ActorFilter { get; init; }
}

// Unified single-writer session for AnimatorBindingDocument and AnimatorOverrideMapDocument (Spec 0308 R1 / ADR 0342 D1).
public sealed class AnimationAssetDocumentSession
{
    private sealed class TxRecord
    {
        public ulong Revision;
        public AnimActorKind Actor;
        public string Summary = string.Empty;
        public bool IsUndone;
        public string BeforeJson = string.Empty;
        public string AfterJson = string.Empty;
        public IReadOnlyList<AnimDiffEntry> Diffs = Array.Empty<AnimDiffEntry>();
        public IReadOnlyList<AnimAssetOperation> ForwardOps = Array.Empty<AnimAssetOperation>();
    }

    private sealed class DocEntry
    {
        public AnimAssetDocKind Kind;
        public string DocumentId = string.Empty;
        public ulong Revision = 1UL;
        public AnimatorBindingDocument? Binding;
        public AnimatorOverrideMapDocument? Override;
        public string? FilePath;
        public string? LastSavedDigest;
        public readonly List<TxRecord> History = new();
        public readonly Dictionary<string, (string PayloadHash, AnimCommitResult Receipt)> Receipts = new(StringComparer.Ordinal);

        public string Serialize() => Kind == AnimAssetDocKind.Binding ? Binding!.Serialize() : Override!.Serialize();
        public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Serialize())));
    }

    private readonly Dictionary<(AnimAssetDocKind Kind, string Id), DocEntry> _docs = new();

    public AnimSessionPolicy Policy { get; set; } = new();

    public void OpenBinding(AnimatorBindingDocument doc, string? filePath = null)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        string id = string.IsNullOrWhiteSpace(doc.BindingId) ? doc.EntityGuid : doc.BindingId;
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("BindingId or EntityGuid is required.", nameof(doc));
        AnimatorBindingDocument clone = doc.Clone();
        if (string.IsNullOrWhiteSpace(clone.BindingId)) clone.BindingId = id;
        string? digest = (filePath is not null && File.Exists(filePath)) ? ComputeFileDigest(filePath) : null;
        _docs[(AnimAssetDocKind.Binding, id)] = new DocEntry
        {
            Kind = AnimAssetDocKind.Binding,
            DocumentId = id,
            Binding = clone,
            FilePath = filePath,
            LastSavedDigest = digest,
        };
    }

    public AnimatorBindingDocument OpenBindingFile(string filePath)
    {
        string text = File.ReadAllText(filePath, Encoding.UTF8);
        AnimatorBindingDocument doc = AnimatorBindingDocument.Deserialize(text);
        if (string.IsNullOrWhiteSpace(doc.BindingId)) doc.BindingId = Path.GetFileNameWithoutExtension(filePath);
        _docs[(AnimAssetDocKind.Binding, doc.BindingId)] = new DocEntry
        {
            Kind = AnimAssetDocKind.Binding,
            DocumentId = doc.BindingId,
            Binding = doc,
            FilePath = filePath,
            LastSavedDigest = ComputeStringDigest(text),
        };
        return doc.Clone();
    }

    public void OpenOverride(AnimatorOverrideMapDocument doc, string? filePath = null)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (string.IsNullOrWhiteSpace(doc.OverrideId)) throw new ArgumentException("OverrideId is required.", nameof(doc));
        string? digest = (filePath is not null && File.Exists(filePath)) ? ComputeFileDigest(filePath) : null;
        _docs[(AnimAssetDocKind.Override, doc.OverrideId)] = new DocEntry
        {
            Kind = AnimAssetDocKind.Override,
            DocumentId = doc.OverrideId,
            Override = doc.Clone(),
            FilePath = filePath,
            LastSavedDigest = digest,
        };
    }

    public AnimatorOverrideMapDocument OpenOverrideFile(string filePath)
    {
        string text = File.ReadAllText(filePath, Encoding.UTF8);
        AnimatorOverrideMapDocument doc = AnimatorOverrideMapDocument.Deserialize(text);
        if (string.IsNullOrWhiteSpace(doc.OverrideId)) doc.OverrideId = Path.GetFileNameWithoutExtension(filePath);
        _docs[(AnimAssetDocKind.Override, doc.OverrideId)] = new DocEntry
        {
            Kind = AnimAssetDocKind.Override,
            DocumentId = doc.OverrideId,
            Override = doc,
            FilePath = filePath,
            LastSavedDigest = ComputeStringDigest(text),
        };
        return doc.Clone();
    }

    public IReadOnlyList<string> ListDocumentIds(AnimAssetDocKind kind) =>
        _docs.Keys.Where(k => k.Kind == kind).Select(static k => k.Id).OrderBy(static id => id, StringComparer.Ordinal).ToArray();

    public AnimatorBindingDocument? ReadBinding(string id) =>
        _docs.TryGetValue((AnimAssetDocKind.Binding, id), out DocEntry? e) ? e.Binding?.Clone() : null;

    public AnimatorOverrideMapDocument? ReadOverride(string id) =>
        _docs.TryGetValue((AnimAssetDocKind.Override, id), out DocEntry? e) ? e.Override?.Clone() : null;

    public ulong GetRevision(AnimAssetDocKind kind, string id) =>
        _docs.TryGetValue((kind, id), out DocEntry? e) ? e.Revision : 0UL;

    public string GetSemanticHash(AnimAssetDocKind kind, string id) =>
        _docs.TryGetValue((kind, id), out DocEntry? e) ? e.ComputeHash() : string.Empty;

    public string? GetFilePath(AnimAssetDocKind kind, string id) =>
        _docs.TryGetValue((kind, id), out DocEntry? e) ? e.FilePath : null;

    public AnimPreviewResult PreviewDiff(AnimAssetCommitRequest req)
    {
        if (!_docs.TryGetValue((req.Kind, req.DocumentId), out DocEntry? e))
        {
            return new AnimPreviewResult
            {
                Ok = false,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, req.DocumentId, Message: $"{req.Kind} '{req.DocumentId}' is not open.") },
            };
        }
        if (req.ExpectedRevision != e.Revision)
        {
            return new AnimPreviewResult
            {
                Ok = false,
                CurrentRevision = e.Revision,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.StaleRevision, req.DocumentId, "revision",
                        Expected: req.ExpectedRevision.ToString(CultureInfo.InvariantCulture),
                        Actual: e.Revision.ToString(CultureInfo.InvariantCulture),
                        Message: $"Expected revision {req.ExpectedRevision}, current is {e.Revision}."),
                },
            };
        }

        bool ok = TryApplyToClone(e, req.Operations, out AnimatorBindingDocument? nextB, out AnimatorOverrideMapDocument? nextO, out List<AnimDiffEntry> diffs, out List<AnimDiagnostic> diags);
        string candHash = ok
            ? ComputeStringDigest(e.Kind == AnimAssetDocKind.Binding ? nextB!.Serialize() : nextO!.Serialize())
            : string.Empty;
        return new AnimPreviewResult
        {
            Ok = ok,
            CurrentRevision = e.Revision,
            CandidateSemanticHash = candHash,
            Diffs = diffs,
            Diagnostics = diags,
        };
    }

    public AnimCommitResult Commit(AnimAssetCommitRequest req)
    {
        if (!_docs.TryGetValue((req.Kind, req.DocumentId), out DocEntry? e))
        {
            return new AnimCommitResult
            {
                Ok = false, RequestId = req.RequestId, Actor = req.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, req.DocumentId, Message: $"{req.Kind} '{req.DocumentId}' is not open.") },
            };
        }
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = e.Revision, Actor = req.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ValidationFailed, req.DocumentId, "requestId", Message: "requestId is required.") },
            };
        }

        string payloadHash = ComputeStringDigest(JsonSerializer.Serialize(req, AnimationControllerDocument.JsonOptions));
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
                Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.RequestIdConflict, req.DocumentId, "requestId", Message: $"requestId '{req.RequestId}' conflicts with prior payload.") },
            };
        }

        if (req.Actor == AnimActorKind.Ai && Policy.Mode != AnimPolicyMode.ScopedAutoApply)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ScopeDenied, req.DocumentId, "policy", Message: $"AI commit denied under policy mode {Policy.Mode}.") },
            };
        }

        if (req.ExpectedRevision != e.Revision)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.StaleRevision, req.DocumentId, "revision",
                        Expected: req.ExpectedRevision.ToString(CultureInfo.InvariantCulture),
                        Actual: e.Revision.ToString(CultureInfo.InvariantCulture),
                        Message: $"Expected revision {req.ExpectedRevision}, current is {e.Revision}."),
                },
            };
        }

        string beforeJson = e.Serialize();
        if (!TryApplyToClone(e, req.Operations, out AnimatorBindingDocument? nextB, out AnimatorOverrideMapDocument? nextO, out List<AnimDiffEntry> diffs, out List<AnimDiagnostic> diags))
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor,
                Diagnostics = diags,
            };
        }

        e.Binding = nextB;
        e.Override = nextO;
        e.Revision++;
        string afterJson = e.Serialize();
        e.History.RemoveAll(static h => h.IsUndone);
        e.History.Add(new TxRecord
        {
            Revision = e.Revision,
            Actor = req.Actor,
            Summary = req.Summary,
            BeforeJson = beforeJson,
            AfterJson = afterJson,
            Diffs = diffs,
            ForwardOps = req.Operations.ToArray(),
        });

        var receipt = new AnimCommitResult
        {
            Ok = true, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor,
            SemanticHash = e.ComputeHash(), Diffs = diffs,
        };
        e.Receipts[req.RequestId] = (payloadHash, receipt);
        return receipt;
    }

    public AnimCommitResult Undo(AnimAssetUndoRequest req)
    {
        if (!_docs.TryGetValue((req.Kind, req.DocumentId), out DocEntry? e))
        {
            return new AnimCommitResult { Ok = false, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, req.DocumentId, Message: $"{req.Kind} '{req.DocumentId}' is not open.") } };
        }
        if (req.Actor == AnimActorKind.Ai && Policy.Mode != AnimPolicyMode.ScopedAutoApply)
            return new AnimCommitResult { Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ScopeDenied, req.DocumentId, "policy", Message: $"AI undo denied under {Policy.Mode}.") } };
        if (req.ExpectedRevision != 0UL && req.ExpectedRevision != e.Revision)
            return new AnimCommitResult { Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.StaleRevision, req.DocumentId, "revision", Expected: req.ExpectedRevision.ToString(CultureInfo.InvariantCulture), Actual: e.Revision.ToString(CultureInfo.InvariantCulture), Message: $"Expected revision {req.ExpectedRevision}, current is {e.Revision}.") } };

        TxRecord? tx = SelectHistoryRecord(e, undone: false, req.TargetRevision, req.ActorFilter);
        if (tx is null)
            return new AnimCommitResult { Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.NothingToUndo, req.DocumentId, Message: "Nothing to undo.") } };
        if (req.Actor == AnimActorKind.Ai && tx.Actor == AnimActorKind.Human && !Policy.AllowAiUndoHumanCommits)
            return new AnimCommitResult { Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ScopeDenied, req.DocumentId, "actor", Message: "AI cannot undo a Human transaction.") } };

        // Refuse if a later non-undone tx mutated the same field (selective safety).
        var txFields = new HashSet<string>(tx.Diffs.Select(static d => $"{d.Aspect}:{d.ObjectId}.{d.Field}"), StringComparer.Ordinal);
        foreach (TxRecord later in e.History.Where(h => !h.IsUndone && h.Revision > tx.Revision))
        {
            if (later.Diffs.Any(d => txFields.Contains($"{d.Aspect}:{d.ObjectId}.{d.Field}")))
            {
                return new AnimCommitResult
                {
                    Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor,
                    Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.UndoConflict, req.DocumentId, "history", Message: $"Cannot selectively undo rev {tx.Revision}; later rev {later.Revision} modified the same field.") },
                };
            }
        }

        // Reconstruct by restoring tx.BeforeJson and replaying independent later non-undone commits.
        if (e.Kind == AnimAssetDocKind.Binding) e.Binding = AnimatorBindingDocument.Deserialize(tx.BeforeJson);
        else e.Override = AnimatorOverrideMapDocument.Deserialize(tx.BeforeJson);

        foreach (TxRecord later in e.History.Where(h => !h.IsUndone && h.Revision > tx.Revision))
        {
            if (!TryApplyToClone(e, later.ForwardOps, out AnimatorBindingDocument? nb, out AnimatorOverrideMapDocument? no, out _, out List<AnimDiagnostic> rDiags))
            {
                return new AnimCommitResult { Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = rDiags };
            }
            e.Binding = nb;
            e.Override = no;
        }

        tx.IsUndone = true;
        e.Revision++;
        return new AnimCommitResult
        {
            Ok = true, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor,
            SemanticHash = e.ComputeHash(),
            Diffs = tx.Diffs.Select(static d => new AnimDiffEntry(d.ObjectId, d.Aspect, d.Field, d.NewValue, d.OldValue)).ToArray(),
        };
    }

    public AnimCommitResult Redo(AnimAssetUndoRequest req)
    {
        if (!_docs.TryGetValue((req.Kind, req.DocumentId), out DocEntry? e))
        {
            return new AnimCommitResult { Ok = false, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, req.DocumentId, Message: $"{req.Kind} '{req.DocumentId}' is not open.") } };
        }
        if (req.Actor == AnimActorKind.Ai && Policy.Mode != AnimPolicyMode.ScopedAutoApply)
            return new AnimCommitResult { Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ScopeDenied, req.DocumentId, "policy", Message: $"AI redo denied under {Policy.Mode}.") } };
        if (req.ExpectedRevision != 0UL && req.ExpectedRevision != e.Revision)
            return new AnimCommitResult { Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.StaleRevision, req.DocumentId, "revision", Expected: req.ExpectedRevision.ToString(CultureInfo.InvariantCulture), Actual: e.Revision.ToString(CultureInfo.InvariantCulture), Message: $"Expected revision {req.ExpectedRevision}, current is {e.Revision}.") } };

        TxRecord? tx = SelectHistoryRecord(e, undone: true, req.TargetRevision, req.ActorFilter);
        if (tx is null)
            return new AnimCommitResult { Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.NothingToRedo, req.DocumentId, Message: "Nothing to redo.") } };
        if (req.Actor == AnimActorKind.Ai && tx.Actor == AnimActorKind.Human && !Policy.AllowAiUndoHumanCommits)
            return new AnimCommitResult { Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ScopeDenied, req.DocumentId, "actor", Message: "AI cannot redo a Human transaction.") } };

        if (!TryApplyToClone(e, tx.ForwardOps, out AnimatorBindingDocument? nb, out AnimatorOverrideMapDocument? no, out List<AnimDiffEntry> diffs, out List<AnimDiagnostic> diags))
            return new AnimCommitResult { Ok = false, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor, Diagnostics = diags };

        e.Binding = nb;
        e.Override = no;
        tx.IsUndone = false;
        e.Revision++;
        return new AnimCommitResult
        {
            Ok = true, Revision = e.Revision, RequestId = req.RequestId, Actor = req.Actor,
            SemanticHash = e.ComputeHash(), Diffs = diffs,
        };
    }

    public AnimSaveResult Save(AnimAssetDocKind kind, string documentId, string? path = null, bool forceOverwrite = false, AnimActorKind actor = AnimActorKind.Human)
    {
        if (!_docs.TryGetValue((kind, documentId), out DocEntry? e))
            return new AnimSaveResult { Ok = false, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, documentId, Message: $"{kind} '{documentId}' is not open.") } };
        if (actor == AnimActorKind.Ai && !Policy.AllowAiDiskSave)
            return new AnimSaveResult { Ok = false, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ScopeDenied, documentId, "save", Message: "AI disk save is disabled by session policy.") } };

        string? targetPath = string.IsNullOrWhiteSpace(path) ? e.FilePath : path;
        if (string.IsNullOrWhiteSpace(targetPath))
            return new AnimSaveResult { Ok = false, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.IoError, documentId, "path", Message: "Save path is required.") } };

        if (!forceOverwrite && File.Exists(targetPath) && e.LastSavedDigest is not null)
        {
            string diskDigest = ComputeFileDigest(targetPath);
            if (!string.Equals(diskDigest, e.LastSavedDigest, StringComparison.Ordinal))
            {
                return new AnimSaveResult
                {
                    Ok = false, Path = targetPath,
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

        string serialized = e.Serialize();
        string? dir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, serialized, new UTF8Encoding(false));
        File.Move(tmp, targetPath, overwrite: true);

        string digest = ComputeStringDigest(serialized);
        e.FilePath = targetPath;
        e.LastSavedDigest = digest;
        return new AnimSaveResult { Ok = true, Path = targetPath, SavedRevision = e.Revision, FileDigest = digest };
    }

    private static TxRecord? SelectHistoryRecord(DocEntry e, bool undone, ulong? targetRev, AnimActorKind? actorFilter)
    {
        IEnumerable<TxRecord> q = e.History.Where(h => h.IsUndone == undone);
        if (targetRev.HasValue) q = q.Where(h => h.Revision == targetRev.Value);
        if (actorFilter.HasValue) q = q.Where(h => h.Actor == actorFilter.Value);
        return undone ? q.FirstOrDefault() : q.LastOrDefault();
    }

    private static bool TryApplyToClone(
        DocEntry e,
        IReadOnlyList<AnimAssetOperation> ops,
        out AnimatorBindingDocument? nextBinding,
        out AnimatorOverrideMapDocument? nextOverride,
        out List<AnimDiffEntry> diffs,
        out List<AnimDiagnostic> diags)
    {
        nextBinding = e.Binding?.Clone();
        nextOverride = e.Override?.Clone();
        diffs = new List<AnimDiffEntry>();
        diags = new List<AnimDiagnostic>();

        foreach (AnimAssetOperation op in ops)
        {
            if (e.Kind == AnimAssetDocKind.Binding && nextBinding is not null)
            {
                switch (op.Kind)
                {
                    case AnimAssetOpKind.SetControllerId:
                        if (!CheckExpected(op.ExpectedValue, nextBinding.ControllerId, e.DocumentId, "controllerId", diags)) return false;
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "binding", "controllerId", nextBinding.ControllerId, op.Value ?? string.Empty));
                        nextBinding.ControllerId = op.Value ?? string.Empty;
                        break;
                    case AnimAssetOpKind.SetOverrideMapId:
                        if (!CheckExpected(op.ExpectedValue, nextBinding.OverrideMapId, e.DocumentId, "overrideMapId", diags)) return false;
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "binding", "overrideMapId", nextBinding.OverrideMapId, op.Value ?? string.Empty));
                        nextBinding.OverrideMapId = op.Value ?? string.Empty;
                        break;
                    case AnimAssetOpKind.SetSkeletonSignature:
                        if (!CheckExpected(op.ExpectedValue, nextBinding.SkeletonSignature, e.DocumentId, "skeletonSignature", diags)) return false;
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "binding", "skeletonSignature", nextBinding.SkeletonSignature, op.Value ?? string.Empty));
                        nextBinding.SkeletonSignature = op.Value ?? string.Empty;
                        break;
                    case AnimAssetOpKind.SetEntityGuid:
                        if (!CheckExpected(op.ExpectedValue, nextBinding.EntityGuid, e.DocumentId, "entityGuid", diags)) return false;
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "binding", "entityGuid", nextBinding.EntityGuid, op.Value ?? string.Empty));
                        nextBinding.EntityGuid = op.Value ?? string.Empty;
                        break;
                    case AnimAssetOpKind.SetPartEntityGuids:
                        string oldParts = string.Join(",", nextBinding.PartEntityGuids);
                        nextBinding.PartEntityGuids = op.PartEntityGuids is not null ? new List<string>(op.PartEntityGuids) : new List<string>();
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "binding", "partEntityGuids", oldParts, string.Join(",", nextBinding.PartEntityGuids)));
                        break;
                    case AnimAssetOpKind.SetDefaultParam:
                        string pk = (op.ParamKind ?? "float").ToLowerInvariant();
                        if (pk == "bool" && bool.TryParse(op.Value, out bool bv))
                        {
                            string? oldB = nextBinding.DefaultBoolOverrides.TryGetValue(op.Field, out bool ob) ? (ob ? "true" : "false") : null;
                            nextBinding.DefaultBoolOverrides[op.Field] = bv;
                            diffs.Add(new AnimDiffEntry(e.DocumentId, "binding", $"defaultBool.{op.Field}", oldB, op.Value));
                        }
                        else if (pk == "int" && int.TryParse(op.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                        {
                            string? oldI = nextBinding.DefaultIntOverrides.TryGetValue(op.Field, out int oi) ? oi.ToString(CultureInfo.InvariantCulture) : null;
                            nextBinding.DefaultIntOverrides[op.Field] = iv;
                            diffs.Add(new AnimDiffEntry(e.DocumentId, "binding", $"defaultInt.{op.Field}", oldI, op.Value));
                        }
                        else if (pk == "float" && float.TryParse(op.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float fv) && float.IsFinite(fv))
                        {
                            string? oldF = nextBinding.DefaultFloatOverrides.TryGetValue(op.Field, out float of) ? of.ToString("G", CultureInfo.InvariantCulture) : null;
                            nextBinding.DefaultFloatOverrides[op.Field] = fv;
                            diffs.Add(new AnimDiffEntry(e.DocumentId, "binding", $"defaultFloat.{op.Field}", oldF, op.Value));
                        }
                        else
                        {
                            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, e.DocumentId, op.Field, Actual: op.Value, Message: $"Invalid {pk} value '{op.Value}' for default param '{op.Field}'."));
                            return false;
                        }
                        break;
                    case AnimAssetOpKind.RemoveDefaultParam:
                        nextBinding.DefaultBoolOverrides.Remove(op.Field);
                        nextBinding.DefaultIntOverrides.Remove(op.Field);
                        nextBinding.DefaultFloatOverrides.Remove(op.Field);
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "binding", $"defaultParam.{op.Field}", "present", null));
                        break;
                    case AnimAssetOpKind.ReplaceJson:
                        nextBinding = AnimatorBindingDocument.Deserialize(op.Value ?? "{}");
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "binding", "document", "prior", "replaced"));
                        break;
                    default:
                        diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, e.DocumentId, "operation", Actual: op.Kind.ToString(), Message: $"Unsupported binding operation '{op.Kind}'."));
                        return false;
                }
            }
            else if (e.Kind == AnimAssetDocKind.Override && nextOverride is not null)
            {
                switch (op.Kind)
                {
                    case AnimAssetOpKind.SetBaseControllerId:
                        if (!CheckExpected(op.ExpectedValue, nextOverride.BaseControllerId, e.DocumentId, "baseControllerId", diags)) return false;
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "override", "baseControllerId", nextOverride.BaseControllerId, op.Value ?? string.Empty));
                        nextOverride.BaseControllerId = op.Value ?? string.Empty;
                        break;
                    case AnimAssetOpKind.SetSkeletonSignature:
                        if (!CheckExpected(op.ExpectedValue, nextOverride.SkeletonSignature, e.DocumentId, "skeletonSignature", diags)) return false;
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "override", "skeletonSignature", nextOverride.SkeletonSignature, op.Value ?? string.Empty));
                        nextOverride.SkeletonSignature = op.Value ?? string.Empty;
                        break;
                    case AnimAssetOpKind.UpsertOverrideEntry:
                        if (op.OverrideEntry is null)
                        {
                            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, e.DocumentId, "overrideEntry", Message: "OverrideEntry is required."));
                            return false;
                        }
                        int idx = nextOverride.Entries.FindIndex(x =>
                            (!string.IsNullOrEmpty(op.OverrideEntry.StateId) && string.Equals(x.StateId, op.OverrideEntry.StateId, StringComparison.Ordinal)) ||
                            (!string.IsNullOrEmpty(op.OverrideEntry.SourceClipId) && string.Equals(x.SourceClipId, op.OverrideEntry.SourceClipId, StringComparison.Ordinal)));
                        string? oldTarget = idx >= 0 ? nextOverride.Entries[idx].TargetClipId : null;
                        if (idx >= 0) nextOverride.Entries[idx] = op.OverrideEntry.Clone();
                        else nextOverride.Entries.Add(op.OverrideEntry.Clone());
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "override", $"entry.{op.OverrideEntry.StateId}", oldTarget, op.OverrideEntry.TargetClipId));
                        break;
                    case AnimAssetOpKind.RemoveOverrideEntry:
                        int remIdx = nextOverride.Entries.FindIndex(x =>
                            string.Equals(x.StateId, op.Field, StringComparison.Ordinal) ||
                            string.Equals(x.SourceClipId, op.Field, StringComparison.Ordinal));
                        if (remIdx < 0)
                        {
                            diags.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, e.DocumentId, op.Field, Message: $"Override entry '{op.Field}' not found."));
                            return false;
                        }
                        string oldRem = nextOverride.Entries[remIdx].TargetClipId;
                        nextOverride.Entries.RemoveAt(remIdx);
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "override", $"entry.{op.Field}", oldRem, null));
                        break;
                    case AnimAssetOpKind.ReplaceJson:
                        nextOverride = AnimatorOverrideMapDocument.Deserialize(op.Value ?? "{}");
                        diffs.Add(new AnimDiffEntry(e.DocumentId, "override", "document", "prior", "replaced"));
                        break;
                    default:
                        diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, e.DocumentId, "operation", Actual: op.Kind.ToString(), Message: $"Unsupported override operation '{op.Kind}'."));
                        return false;
                }
            }
        }

        if (e.Kind == AnimAssetDocKind.Binding && nextBinding is not null)
        {
            if (string.IsNullOrWhiteSpace(nextBinding.EntityGuid))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, e.DocumentId, "entityGuid", Message: "Binding entityGuid is required."));
            if (string.IsNullOrWhiteSpace(nextBinding.ControllerId))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, e.DocumentId, "controllerId", Message: "Binding controllerId is required."));
        }
        else if (e.Kind == AnimAssetDocKind.Override && nextOverride is not null)
        {
            if (string.IsNullOrWhiteSpace(nextOverride.OverrideId))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, e.DocumentId, "overrideId", Message: "OverrideId is required."));
        }
        return diags.Count == 0;
    }

    private static bool CheckExpected(string? expected, string actual, string docId, string field, List<AnimDiagnostic> diags)
    {
        if (expected is not null && !string.Equals(expected, actual, StringComparison.Ordinal))
        {
            diags.Add(new AnimDiagnostic(AnimErrorCode.PreconditionMismatch, docId, field, Expected: expected, Actual: actual,
                Message: $"Precondition mismatch on '{field}': expected '{expected}', actual '{actual}'."));
            return false;
        }
        return true;
    }

    private static string ComputeFileDigest(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static string ComputeStringDigest(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

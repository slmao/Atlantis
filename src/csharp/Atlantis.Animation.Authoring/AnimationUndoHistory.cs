using System;
using System.Collections.Generic;

namespace Atlantis.Animation.Authoring;

public readonly record struct AnimTargetPath(string ObjectId, string Aspect, string Field);

public sealed class AnimTransactionRecord
{
    public ulong Revision { get; init; }
    public string RequestId { get; init; } = string.Empty;
    public AnimActorKind Actor { get; init; }
    public string Summary { get; init; } = string.Empty;
    public IReadOnlyList<AnimOperation> ForwardOps { get; init; } = Array.Empty<AnimOperation>();
    public IReadOnlyList<AnimOperation> InverseOps { get; init; } = Array.Empty<AnimOperation>();
    public IReadOnlySet<AnimTargetPath> TouchedPaths { get; init; } = new HashSet<AnimTargetPath>();
    public IReadOnlySet<string> CreatedIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<string> DeletedIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<string> ReferencedIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public bool IsUndone { get; set; }
    public ulong? UndoOfRevision { get; init; }
}

// Forward-revision transaction history with selective undo/redo conflict detection (Spec 0271 R7).
public sealed class AnimationUndoHistory
{
    public const int DefaultMaxDepth = 256;

    private readonly List<AnimTransactionRecord> _records = new();
    private readonly int _maxDepth;

    public AnimationUndoHistory(int maxDepth = DefaultMaxDepth) => _maxDepth = Math.Max(1, maxDepth);

    public IReadOnlyList<AnimTransactionRecord> Records => _records;

    public void Append(AnimTransactionRecord record)
    {
        _records.Add(record);
        while (_records.Count > _maxDepth) _records.RemoveAt(0);
    }

    public AnimTransactionRecord? FindLatestUndoable(AnimActorKind? actorFilter = null)
    {
        for (int i = _records.Count - 1; i >= 0; --i)
        {
            AnimTransactionRecord r = _records[i];
            if (!r.IsUndone && !r.UndoOfRevision.HasValue && (!actorFilter.HasValue || r.Actor == actorFilter.Value))
                return r;
        }
        return null;
    }

    public AnimTransactionRecord? FindLatestRedoable(AnimActorKind? actorFilter = null)
    {
        for (int i = _records.Count - 1; i >= 0; --i)
        {
            AnimTransactionRecord r = _records[i];
            if (r.IsUndone && !r.UndoOfRevision.HasValue && (!actorFilter.HasValue || r.Actor == actorFilter.Value))
                return r;
        }
        return null;
    }

    public AnimTransactionRecord? FindByRevision(ulong revision)
    {
        foreach (AnimTransactionRecord r in _records)
            if (r.Revision == revision) return r;
        return null;
    }

    public List<AnimTargetPath> GetChangedPathsSince(ulong revision)
    {
        var changed = new List<AnimTargetPath>();
        foreach (AnimTransactionRecord r in _records)
        {
            if (r.Revision <= revision) continue;
            foreach (AnimTargetPath p in r.TouchedPaths) changed.Add(p);
        }
        return changed;
    }

    public bool TryFindUndoConflict(
        AnimTransactionRecord target,
        out AnimTransactionRecord? conflictingTx,
        out AnimTargetPath conflictingPath,
        out bool isDependencyConflict)
    {
        foreach (AnimTransactionRecord later in _records)
        {
            if (later.Revision <= target.Revision || later.IsUndone || later.UndoOfRevision.HasValue) continue;

            foreach (string createdId in target.CreatedIds)
            {
                if (later.ReferencedIds.Contains(createdId))
                {
                    conflictingTx = later;
                    conflictingPath = new AnimTargetPath(createdId, "dependency", "ref");
                    isDependencyConflict = true;
                    return true;
                }
            }

            foreach (AnimTargetPath p in later.TouchedPaths)
            {
                if (target.CreatedIds.Contains(p.ObjectId) ||
                    target.DeletedIds.Contains(p.ObjectId) ||
                    target.TouchedPaths.Contains(p))
                {
                    conflictingTx = later;
                    conflictingPath = p;
                    isDependencyConflict = target.CreatedIds.Contains(p.ObjectId);
                    return true;
                }
            }
        }

        conflictingTx = null;
        conflictingPath = default;
        isDependencyConflict = false;
        return false;
    }

    public bool TryFindRedoConflict(
        AnimTransactionRecord target,
        out AnimTransactionRecord? conflictingTx,
        out AnimTargetPath conflictingPath)
    {
        ulong afterRev = target.Revision;
        foreach (AnimTransactionRecord rec in _records)
            if (rec.UndoOfRevision == target.Revision && rec.Revision > afterRev)
                afterRev = rec.Revision;

        foreach (AnimTransactionRecord later in _records)
        {
            if (later.Revision <= afterRev || later.IsUndone || later.UndoOfRevision.HasValue) continue;
            foreach (AnimTargetPath p in later.TouchedPaths)
            {
                if (target.CreatedIds.Contains(p.ObjectId) ||
                    target.DeletedIds.Contains(p.ObjectId) ||
                    target.TouchedPaths.Contains(p))
                {
                    conflictingTx = later;
                    conflictingPath = p;
                    return true;
                }
            }
        }

        conflictingTx = null;
        conflictingPath = default;
        return false;
    }
}

using System;
using System.Collections.Generic;

namespace Atlantis.Ui.Authoring;

public readonly record struct UiTargetPath(string NodeId, string? PartId, string Aspect, string Key);

public sealed class UiTransactionRecord
{
    public ulong Revision { get; init; }
    public string RequestId { get; init; } = string.Empty;
    public UiActorKind Actor { get; init; }
    public string Summary { get; init; } = string.Empty;
    public IReadOnlyList<UiOperation> ForwardOps { get; init; } = Array.Empty<UiOperation>();
    public IReadOnlyList<UiOperation> InverseOps { get; init; } = Array.Empty<UiOperation>();
    public IReadOnlySet<UiTargetPath> TouchedPaths { get; init; } = new HashSet<UiTargetPath>();
    public IReadOnlySet<string> CreatedNodeIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<string> DeletedNodeIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public bool IsUndone { get; set; }
    public ulong? UndoOfRevision { get; init; }
}

public sealed class UiUndoHistory
{
    public const int DefaultMaxDepth = 256;

    private readonly List<UiTransactionRecord> _records = new();
    private readonly int _maxDepth;

    public UiUndoHistory(int maxDepth = DefaultMaxDepth)
    {
        _maxDepth = Math.Max(1, maxDepth);
    }

    public IReadOnlyList<UiTransactionRecord> Records => _records;

    public void Append(UiTransactionRecord record)
    {
        _records.Add(record);
        while (_records.Count > _maxDepth) _records.RemoveAt(0);
    }

    public UiTransactionRecord? FindLatestUndoable(UiActorKind? actorFilter = null)
    {
        for (int i = _records.Count - 1; i >= 0; --i)
        {
            UiTransactionRecord r = _records[i];
            if (!r.IsUndone && !r.UndoOfRevision.HasValue && (!actorFilter.HasValue || r.Actor == actorFilter.Value))
                return r;
        }
        return null;
    }

    public UiTransactionRecord? FindLatestRedoable(UiActorKind? actorFilter = null)
    {
        for (int i = _records.Count - 1; i >= 0; --i)
        {
            UiTransactionRecord r = _records[i];
            if (r.IsUndone && !r.UndoOfRevision.HasValue && (!actorFilter.HasValue || r.Actor == actorFilter.Value))
                return r;
        }
        return null;
    }

    public UiTransactionRecord? FindByRevision(ulong revision)
    {
        foreach (UiTransactionRecord r in _records)
            if (r.Revision == revision) return r;
        return null;
    }

    // Detects later active transactions overlapping with the target transaction's nodes or paths.
    public bool TryFindUndoConflict(UiTransactionRecord target, out UiTransactionRecord? conflictingTx, out UiTargetPath conflictingPath)
    {
        foreach (UiTransactionRecord later in _records)
        {
            if (later.Revision <= target.Revision || later.IsUndone || later.UndoOfRevision.HasValue) continue;
            foreach (UiTargetPath p in later.TouchedPaths)
            {
                if (target.CreatedNodeIds.Contains(p.NodeId) ||
                    target.DeletedNodeIds.Contains(p.NodeId) ||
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

    // Detects later active transactions overlapping a target transaction before redo to prevent silent overwrite (Spec 0248 R5).
    public bool TryFindRedoConflict(UiTransactionRecord target, out UiTransactionRecord? conflictingTx, out UiTargetPath conflictingPath)
    {
        ulong afterRev = target.Revision;
        foreach (UiTransactionRecord rec in _records)
            if (rec.UndoOfRevision == target.Revision && rec.Revision > afterRev)
                afterRev = rec.Revision;

        foreach (UiTransactionRecord later in _records)
        {
            if (later.Revision <= afterRev || later.IsUndone || later.UndoOfRevision.HasValue) continue;
            foreach (UiTargetPath p in later.TouchedPaths)
            {
                if (target.CreatedNodeIds.Contains(p.NodeId) ||
                    target.DeletedNodeIds.Contains(p.NodeId) ||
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

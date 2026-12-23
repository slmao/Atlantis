using System;
using System.Collections.Generic;

namespace Atlantis.Animation.Authoring;

public readonly record struct AnimTargetPath(string ObjectId, string Aspect, string Field, string? ParentId = null)
{
    public string ScopedKey => string.IsNullOrEmpty(ParentId) ? ObjectId : BuildChildKey(Aspect, ParentId, ObjectId);

    public static string BuildChildKey(string aspect, string parentId, string childId) =>
        $"state/{parentId}/{aspect}/{childId}";
}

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
    public ulong? UndoneAtRevision { get; set; }
    public ulong LastAppliedRevision { get; set; }
    public ulong? UndoOfRevision { get; init; }
    public ulong? RedoOfRevision { get; init; }

    public bool IsLogicalTransaction => !UndoOfRevision.HasValue && !RedoOfRevision.HasValue;
}

// Forward-revision transaction history with LIFO undo/redo and hierarchical subtree conflict detection (Spec 0271 R7 / C02 / C03).
public sealed class AnimationUndoHistory
{
    public const int DefaultMaxDepth = 256;

    private readonly List<AnimTransactionRecord> _records = new();
    private readonly int _maxDepth;

    public AnimationUndoHistory(int maxDepth = DefaultMaxDepth) => _maxDepth = Math.Max(1, maxDepth);

    public IReadOnlyList<AnimTransactionRecord> Records => _records;

    public void Append(AnimTransactionRecord record)
    {
        if (record.LastAppliedRevision == 0UL) record.LastAppliedRevision = record.Revision;
        _records.Add(record);
        while (_records.Count > _maxDepth) _records.RemoveAt(0);
    }

    public AnimTransactionRecord? FindLatestUndoable(AnimActorKind? actorFilter = null)
    {
        AnimTransactionRecord? best = null;
        foreach (AnimTransactionRecord r in _records)
        {
            if (!r.IsLogicalTransaction || r.IsUndone) continue;
            if (actorFilter.HasValue && r.Actor != actorFilter.Value) continue;
            if (best is null ||
                r.LastAppliedRevision > best.LastAppliedRevision ||
                (r.LastAppliedRevision == best.LastAppliedRevision && r.Revision > best.Revision))
            {
                best = r;
            }
        }
        return best;
    }

    // Strict LIFO redo order: returns the most recently undone transaction matching actorFilter (C03).
    public AnimTransactionRecord? FindLatestRedoable(AnimActorKind? actorFilter = null)
    {
        AnimTransactionRecord? best = null;
        foreach (AnimTransactionRecord r in _records)
        {
            if (!r.IsLogicalTransaction || !r.IsUndone) continue;
            if (actorFilter.HasValue && r.Actor != actorFilter.Value) continue;
            ulong rOrder = r.UndoneAtRevision ?? r.Revision;
            ulong bestOrder = best is null ? 0UL : (best.UndoneAtRevision ?? best.Revision);
            if (best is null || rOrder > bestOrder || (rOrder == bestOrder && r.Revision > best.Revision))
                best = r;
        }
        return best;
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
            if (!later.IsLogicalTransaction || later.IsUndone || later.Revision <= target.Revision) continue;

            // Check specific touched paths first (including nested children under a created/deleted parent state, C02).
            foreach (AnimTargetPath p in later.TouchedPaths)
            {
                bool touchesCreated = ContainsPathTarget(target.CreatedIds, p);
                bool touchesDeleted = ContainsPathTarget(target.DeletedIds, p);
                if (touchesCreated || touchesDeleted || target.TouchedPaths.Contains(p))
                {
                    conflictingTx = later;
                    conflictingPath = p;
                    isDependencyConflict = touchesCreated;
                    return true;
                }
            }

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
        foreach (AnimTransactionRecord later in _records)
        {
            if (!later.IsLogicalTransaction || later.IsUndone || later.Revision <= target.Revision) continue;
            foreach (AnimTargetPath p in later.TouchedPaths)
            {
                if (ContainsPathTarget(target.CreatedIds, p) ||
                    ContainsPathTarget(target.DeletedIds, p) ||
                    target.TouchedPaths.Contains(p))
                {
                    conflictingTx = later;
                    conflictingPath = p;
                    return true;
                }
            }

            foreach (string deletedId in target.DeletedIds)
            {
                if (later.ReferencedIds.Contains(deletedId))
                {
                    conflictingTx = later;
                    conflictingPath = new AnimTargetPath(deletedId, "dependency", "ref");
                    return true;
                }
            }
        }

        conflictingTx = null;
        conflictingPath = default;
        return false;
    }

    private static bool ContainsPathTarget(IReadOnlySet<string> ids, in AnimTargetPath p)
    {
        if (ids.Count == 0) return false;
        if (ids.Contains(p.ScopedKey)) return true;
        if (!string.IsNullOrEmpty(p.ParentId)) return ids.Contains(p.ParentId);
        return ids.Contains(p.ObjectId);
    }
}

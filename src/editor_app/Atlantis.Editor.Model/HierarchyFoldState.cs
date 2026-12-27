using System.Collections.Generic;
using System.Linq;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

// Pure-managed Hierarchy subtree fold state; bypassed automatically while search/filters are active.
public sealed class HierarchyFoldState
{
    private readonly HashSet<EntityGuid> _collapsed = [];

    public int CollapsedCount => _collapsed.Count;

    public bool IsCollapsed(EntityGuid node) => _collapsed.Contains(node);

    public bool Toggle(EntityGuid node)
    {
        if (!_collapsed.Remove(node))
        {
            _collapsed.Add(node);
            return true;
        }
        return false;
    }

    public bool Expand(EntityGuid node) => _collapsed.Remove(node);

    public bool Collapse(EntityGuid node) => _collapsed.Add(node);

    public void ExpandAll() => _collapsed.Clear();

    public void CollapseAll(IEnumerable<HierarchyRow> rows)
    {
        _collapsed.Clear();
        foreach (var row in rows)
            if (row.Parent is EntityGuid parent) _collapsed.Add(parent);
    }

    // Expands every collapsed ancestor of the target node so selecting/revealing makes it visible.
    public bool ExpandAncestors(EntityGuid node, IReadOnlyDictionary<EntityGuid, HierarchyRow> byId)
    {
        bool changed = false;
        var current = byId.TryGetValue(node, out var row) ? row.Parent : null;
        int guard = 0;
        while (current is EntityGuid parent && guard++ < 512)
        {
            changed |= _collapsed.Remove(parent);
            current = byId.TryGetValue(parent, out var pRow) ? pRow.Parent : null;
        }
        return changed;
    }

    public void Prune(IEnumerable<HierarchyRow> liveRows)
    {
        var live = new HashSet<EntityGuid>(liveRows.Select(r => r.Node));
        _collapsed.IntersectWith(live);
    }

    public IReadOnlyList<HierarchyRow> Apply(IReadOnlyList<HierarchyRow> rows, bool filterActive)
    {
        if (filterActive || _collapsed.Count == 0 || rows.Count == 0) return rows;
        var result = new List<HierarchyRow>(rows.Count);
        int hiddenDepth = int.MaxValue;
        foreach (HierarchyRow row in rows)
        {
            if (row.Depth > hiddenDepth) continue;
            hiddenDepth = int.MaxValue;
            result.Add(row);
            if (_collapsed.Contains(row.Node)) hiddenDepth = row.Depth;
        }
        return result;
    }
}

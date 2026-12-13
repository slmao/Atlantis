using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;

namespace Atlantis.Editor.Model;

public enum RangeSelectionOutcome
{
    Applied,
    Unchanged,
    LimitReached,
    NotVisible,
}

public readonly record struct RangeSelectionResult(
    RangeSelectionOutcome Outcome,
    IReadOnlyList<EntityGuid> Nodes,
    EntityGuid? Anchor,
    EntityGuid? Focus);

/// <summary>
/// UI-free Shift+Click, Ctrl+Shift+Click, and Shift+Up/Down contiguous range selection over displayed Hierarchy rows
/// (Spec 0187 R4). Operates strictly on the displayed projection and enforces RequireDocumentRevision.MaxWrites without
/// partial truncation.
/// </summary>
public static class HierarchyRangeSelection
{
    public static RangeSelectionResult ApplyRange(
        IReadOnlyList<EntityGuid> displayedOrder,
        IReadOnlyList<EntityGuid> currentSelection,
        EntityGuid? anchor,
        EntityGuid target,
        bool additive,
        int maxSelection = RequireDocumentRevision.MaxWrites)
    {
        int targetIndex = IndexOf(displayedOrder, target);
        if (targetIndex < 0)
            return new(RangeSelectionOutcome.NotVisible, currentSelection, anchor, null);

        int anchorIndex = ResolveAnchorIndex(displayedOrder, currentSelection, anchor, targetIndex);
        EntityGuid resolvedAnchor = displayedOrder[anchorIndex];
        int start = Math.Min(anchorIndex, targetIndex);
        int end = Math.Max(anchorIndex, targetIndex);

        var candidate = new List<EntityGuid>();
        var seen = new HashSet<EntityGuid>();
        if (additive)
        {
            foreach (EntityGuid existing in currentSelection)
            {
                if (seen.Add(existing)) candidate.Add(existing);
            }
        }
        for (int i = start; i <= end; ++i)
        {
            EntityGuid node = displayedOrder[i];
            if (seen.Add(node)) candidate.Add(node);
        }

        if (candidate.Count > maxSelection)
            return new(RangeSelectionOutcome.LimitReached, currentSelection, anchor, null);

        if (candidate.SequenceEqual(currentSelection))
            return new(RangeSelectionOutcome.Unchanged, currentSelection, resolvedAnchor, target);

        return new(RangeSelectionOutcome.Applied, candidate, resolvedAnchor, target);
    }

    public static RangeSelectionResult StepFocus(
        IReadOnlyList<EntityGuid> displayedOrder,
        IReadOnlyList<EntityGuid> currentSelection,
        EntityGuid? anchor,
        EntityGuid? focus,
        int delta,
        int maxSelection = RequireDocumentRevision.MaxWrites)
    {
        if (displayedOrder.Count == 0)
            return new(RangeSelectionOutcome.NotVisible, currentSelection, anchor, null);

        int focusIndex = ResolveFocusIndex(displayedOrder, currentSelection, anchor, focus, delta);
        EntityGuid effectiveAnchor = anchor is EntityGuid a && IndexOf(displayedOrder, a) >= 0
            ? a
            : displayedOrder[focusIndex];
        int nextIndex = Math.Clamp(focusIndex + delta, 0, displayedOrder.Count - 1);
        return ApplyRange(displayedOrder, currentSelection, effectiveAnchor, displayedOrder[nextIndex],
            additive: false, maxSelection: maxSelection);
    }

    private static int ResolveAnchorIndex(
        IReadOnlyList<EntityGuid> displayedOrder,
        IReadOnlyList<EntityGuid> currentSelection,
        EntityGuid? anchor,
        int fallbackIndex)
    {
        if (anchor is EntityGuid a)
        {
            int idx = IndexOf(displayedOrder, a);
            if (idx >= 0) return idx;
        }
        foreach (EntityGuid selected in currentSelection)
        {
            int idx = IndexOf(displayedOrder, selected);
            if (idx >= 0) return idx;
        }
        return fallbackIndex;
    }

    private static int ResolveFocusIndex(
        IReadOnlyList<EntityGuid> displayedOrder,
        IReadOnlyList<EntityGuid> currentSelection,
        EntityGuid? anchor,
        EntityGuid? focus,
        int delta)
    {
        if (focus is EntityGuid f)
        {
            int idx = IndexOf(displayedOrder, f);
            if (idx >= 0) return idx;
        }
        if (anchor is EntityGuid a)
        {
            int idx = IndexOf(displayedOrder, a);
            if (idx >= 0) return idx;
        }
        for (int i = currentSelection.Count - 1; i >= 0; --i)
        {
            int idx = IndexOf(displayedOrder, currentSelection[i]);
            if (idx >= 0) return idx;
        }
        return delta >= 0 ? 0 : displayedOrder.Count - 1;
    }

    private static int IndexOf(IReadOnlyList<EntityGuid> list, EntityGuid target)
    {
        for (int i = 0; i < list.Count; ++i)
            if (list[i] == target) return i;
        return -1;
    }
}

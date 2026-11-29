using System;
using System.Collections.Generic;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

public sealed record SelectionVisit(long Lifetime, EntityGuid Node, object Incarnation)
{
    public bool Matches(long lifetime, EntityGuid node, object? incarnation) =>
        Lifetime == lifetime && Node == node && ReferenceEquals(Incarnation, incarnation);
}

public readonly record struct SelectionHistoryCandidate(int Index, SelectionVisit Visit);

public sealed class SelectionHistory
{
    public const int Capacity = 64;
    private readonly List<SelectionVisit> _visits = new();
    private int _cursor = -1;

    public long Revision { get; private set; }

    public void Record(SelectionVisit visit)
    {
        if (_cursor >= 0 && Same(_visits[_cursor], visit)) return;
        _visits.RemoveRange(_cursor + 1, _visits.Count - _cursor - 1);
        _visits.Add(visit);
        if (_visits.Count > Capacity) _visits.RemoveAt(0);
        _cursor = _visits.Count - 1;
        ++Revision;
    }

    public IEnumerable<SelectionHistoryCandidate> Candidates(bool forward, SelectionVisit? active)
    {
        if (_cursor < 0) yield break;
        int step = forward ? 1 : -1;
        int start = forward || Same(_visits[_cursor], active) ? _cursor + step : _cursor;
        for (int i = start; i >= 0 && i < _visits.Count; i += step)
            if (!Same(_visits[i], active))
                yield return new(i, _visits[i]);
    }

    public bool Move(SelectionHistoryCandidate candidate, long revision)
    {
        if (revision != Revision || candidate.Index < 0 || candidate.Index >= _visits.Count ||
            !ReferenceEquals(candidate.Visit, _visits[candidate.Index])) return false;
        _cursor = candidate.Index;
        ++Revision;
        return true;
    }

    public void Reset()
    {
        _visits.Clear();
        _cursor = -1;
        ++Revision;
    }

    private static bool Same(SelectionVisit visit, SelectionVisit? other) =>
        other is not null && visit.Matches(other.Lifetime, other.Node, other.Incarnation);
}

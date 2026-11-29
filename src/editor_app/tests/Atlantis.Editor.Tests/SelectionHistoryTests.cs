using System.Linq;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void SelectionHistoryChecks()
    {
        var a = new SelectionVisit(4, EntityGuid.Parse("3fe35ed7-7733-8bdf-8475-c9c83397143f"), new object());
        var b = new SelectionVisit(4, EntityGuid.Parse("3fe35ed5-6a33-8bdf-8475-c9c8339611d9"), new object());
        var c = b with { Incarnation = new object() };
        var history = new SelectionHistory();
        history.Record(a);
        var first = history.Revision;
        history.Record(a with { });
        Check(history.Revision == first && !history.Candidates(false, a).Any(), "selection history deduplicates current identity");
        history.Record(b);
        history.Record(a);
        Check(history.Candidates(false, a).Select(visit => visit.Visit).SequenceEqual([b]),
            "selection history retains repeat visits and avoids no-op destinations");
        Check(history.Candidates(false, null).Select(visit => visit.Visit).SequenceEqual([a, b, a]),
            "Back from no selection starts at the cursor");
        Check(history.Move(history.Candidates(false, a).Single(), history.Revision) &&
              history.Candidates(true, b).Single().Visit == a, "Back leaves the old visit reachable through Forward");
        var forward = history.Candidates(true, b).Single();
        var oldRevision = history.Revision;
        history.Record(c);
        Check(!history.Move(forward, oldRevision) && !history.Candidates(true, c).Any() &&
              history.Candidates(false, c).First().Visit == b, "a new explicit visit invalidates old forward and held cursor");
        Check(!b.Matches(c.Lifetime, c.Node, c.Incarnation) &&
              !b.Matches(b.Lifetime + 1, b.Node, b.Incarnation),
            "history distinguishes GUID reuse and another document lifetime");
        history.Reset();
        Check(!history.Candidates(false, null).Any() && !history.Candidates(true, null).Any(),
            "confirmed reopens reset both directions");
        for (int i = 0; i < SelectionHistory.Capacity + 3; ++i)
            history.Record(a with { Incarnation = new object() });
        Check(history.Candidates(false, null).Count() == SelectionHistory.Capacity,
            "selection history caps retained visits at 64");
    }
}

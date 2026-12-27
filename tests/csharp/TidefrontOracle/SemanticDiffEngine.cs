using System;
using System.Collections.Generic;
using Tidefront.GameLogic;

namespace TidefrontOracle;

public sealed record DiffWitness(ulong Tick, SemanticPhase Phase, string EntityId, string Summary);

// Four-column sequential diff preventing expected window edits from masking protected deviations.
public sealed record FourColumnDiffReport(
    DiffWitness? FirstExpectedChange,
    DiffWitness? FirstProtectedDeviation,
    AssertionResult? FirstAssertionFailure,
    DiffWitness? FirstCrossHostDivergence);

public static class SemanticDiffEngine
{
    public static FourColumnDiffReport Compare(
        TidefrontSemanticTrace baseline,
        TidefrontSemanticTrace candidate,
        ulong windowStartTick,
        AssertionResult? firstAssertionFailure,
        TidefrontSemanticTrace? crossHostTrace = null)
    {
        DiffWitness? firstProtected = FindFirstProtectedDeviation(baseline, candidate, windowStartTick);
        DiffWitness? firstExpected = FindFirstExpectedChange(baseline, candidate, windowStartTick);
        DiffWitness? firstCrossHost = crossHostTrace is null ? null : FindFirstExactDivergence(candidate, crossHostTrace);
        return new FourColumnDiffReport(firstExpected, firstProtected, firstAssertionFailure, firstCrossHost);
    }

    public static DiffWitness? FindFirstExactDivergence(TidefrontSemanticTrace left, TidefrontSemanticTrace right)
    {
        int n = Math.Min(left.Entries.Count, right.Entries.Count);
        for (int i = 0; i < n; ++i)
        {
            SemanticTraceEntry a = left.Entries[i];
            SemanticTraceEntry b = right.Entries[i];
            if (a != b)
                return new DiffWitness(Math.Min(a.Tick, b.Tick), a.Phase, a.LogicalEntityId,
                    $"Entry[{i}] mismatch: left=({a.Tick},{a.Phase},{a.LogicalEntityId},{a.EventKind},{a.CanonicalPayload}) vs right=({b.Tick},{b.Phase},{b.LogicalEntityId},{b.EventKind},{b.CanonicalPayload})");
        }
        if (left.Entries.Count != right.Entries.Count)
        {
            ulong t = left.Entries.Count > right.Entries.Count ? left.Entries[n].Tick : right.Entries[n].Tick;
            return new DiffWitness(t, SemanticPhase.TickEnd, "<trace>", $"Entry count mismatch: {left.Entries.Count} vs {right.Entries.Count}");
        }

        int m = Math.Min(left.TickObservations.Count, right.TickObservations.Count);
        for (int i = 0; i < m; ++i)
        {
            TickObservation a = left.TickObservations[i];
            TickObservation b = right.TickObservations[i];
            if (a != b)
                return new DiffWitness(a.Tick, SemanticPhase.TickEnd, "<tick>",
                    $"Tick[{a.Tick}] mismatch: left=({a.ActiveThreatCount},{a.ViewportProjectedCount},{a.ProtectedStateDigest[..8]}) vs right=({b.ActiveThreatCount},{b.ViewportProjectedCount},{b.ProtectedStateDigest[..8]})");
        }
        if (left.TickObservations.Count != right.TickObservations.Count)
            return new DiffWitness((ulong)m, SemanticPhase.TickEnd, "<tick>",
                $"TickObservation count mismatch: {left.TickObservations.Count} vs {right.TickObservations.Count}");
        return null;
    }

    private static DiffWitness? FindFirstProtectedDeviation(
        TidefrontSemanticTrace baseline,
        TidefrontSemanticTrace candidate,
        ulong windowStartTick)
    {
        // Check prefix [0, windowStartTick) semantic events sequentially for any unauthorized divergence.
        var bPrefix = new List<SemanticTraceEntry>();
        var cPrefix = new List<SemanticTraceEntry>();
        foreach (SemanticTraceEntry e in baseline.Entries)
            if (e.Tick < windowStartTick) bPrefix.Add(e);
        foreach (SemanticTraceEntry e in candidate.Entries)
            if (e.Tick < windowStartTick) cPrefix.Add(e);

        int n = Math.Min(bPrefix.Count, cPrefix.Count);
        for (int i = 0; i < n; ++i)
        {
            if (bPrefix[i] != cPrefix[i])
            {
                SemanticTraceEntry a = bPrefix[i], b = cPrefix[i];
                return new DiffWitness(Math.Min(a.Tick, b.Tick), a.Phase, a.LogicalEntityId,
                    $"Prefix event mismatch: base=({a.EventKind}:{a.CanonicalPayload}) vs cand=({b.EventKind}:{b.CanonicalPayload})");
            }
        }
        if (bPrefix.Count != cPrefix.Count)
        {
            SemanticTraceEntry extra = bPrefix.Count > cPrefix.Count ? bPrefix[n] : cPrefix[n];
            return new DiffWitness(extra.Tick, extra.Phase, extra.LogicalEntityId,
                $"Prefix event count mismatch ({bPrefix.Count} vs {cPrefix.Count}).");
        }

        // Check end-of-tick protected-state digest across ALL ticks (catches silent turret or wave-1/2 writes).
        int m = Math.Min(baseline.TickObservations.Count, candidate.TickObservations.Count);
        for (int i = 0; i < m; ++i)
        {
            TickObservation a = baseline.TickObservations[i];
            TickObservation b = candidate.TickObservations[i];
            if (a.ProtectedStateDigest != b.ProtectedStateDigest)
            {
                return new DiffWitness(a.Tick, SemanticPhase.TickEnd, "<protected_state>",
                    $"ProtectedStateDigest diverged at tick {a.Tick}: base={a.ProtectedStateDigest[..10]} vs cand={b.ProtectedStateDigest[..10]}");
            }
            if (a.Tick < windowStartTick && (a.ActiveThreatCount != b.ActiveThreatCount || a.Score != b.Score))
            {
                return new DiffWitness(a.Tick, SemanticPhase.TickEnd, "<prefix_state>",
                    $"Prefix tick state diverged at tick {a.Tick}: threats {a.ActiveThreatCount}->{b.ActiveThreatCount}, score {a.Score}->{b.Score}");
            }
        }
        return null;
    }

    private static DiffWitness? FindFirstExpectedChange(
        TidefrontSemanticTrace baseline,
        TidefrontSemanticTrace candidate,
        ulong windowStartTick)
    {
        var bWin = new List<SemanticTraceEntry>();
        var cWin = new List<SemanticTraceEntry>();
        foreach (SemanticTraceEntry e in baseline.Entries)
            if (e.Tick >= windowStartTick) bWin.Add(e);
        foreach (SemanticTraceEntry e in candidate.Entries)
            if (e.Tick >= windowStartTick) cWin.Add(e);

        int n = Math.Min(bWin.Count, cWin.Count);
        for (int i = 0; i < n; ++i)
        {
            if (bWin[i] != cWin[i])
            {
                SemanticTraceEntry a = bWin[i], b = cWin[i];
                return new DiffWitness(Math.Min(a.Tick, b.Tick), b.Phase, b.LogicalEntityId,
                    $"Window change: base=({a.Tick},{a.LogicalEntityId},{a.EventKind}) vs cand=({b.Tick},{b.LogicalEntityId},{b.EventKind})");
            }
        }
        if (bWin.Count != cWin.Count)
        {
            SemanticTraceEntry extra = bWin.Count > cWin.Count ? bWin[n] : cWin[n];
            return new DiffWitness(extra.Tick, extra.Phase, extra.LogicalEntityId,
                $"Window event count delta ({bWin.Count} vs {cWin.Count}).");
        }
        return null;
    }
}

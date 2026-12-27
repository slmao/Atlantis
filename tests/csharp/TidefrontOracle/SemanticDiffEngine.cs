using System;
using System.Collections.Generic;
using Tidefront.GameLogic;

namespace TidefrontOracle;

public sealed record DiffWitness(ulong Tick, SemanticPhase Phase, string EntityId, string Summary);

// Four-column chronological diff preventing expected window edits from masking protected deviations.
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
        TidefrontSemanticTrace? crossHostTrace = null,
        ulong windowEndTick = TidefrontLevel.DefaultScheduleEndTick)
    {
        DiffWitness? firstProtected = FindFirstProtectedDeviation(baseline, candidate, windowStartTick);
        DiffWitness? firstExpected = FindFirstExpectedChange(baseline, candidate, windowStartTick, windowEndTick);
        DiffWitness? firstCrossHost = crossHostTrace is null ? null : FindFirstExactDivergence(candidate, crossHostTrace);
        return new FourColumnDiffReport(firstExpected, firstProtected, firstAssertionFailure, firstCrossHost);
    }

    // Compares event and tick-observation streams in chronological tick order (entries at tick t, then observation at tick t).
    public static DiffWitness? FindFirstExactDivergence(TidefrontSemanticTrace left, TidefrontSemanticTrace right)
    {
        var lEntries = GroupByTick(left.Entries);
        var rEntries = GroupByTick(right.Entries);
        var lObs = IndexObservations(left.TickObservations);
        var rObs = IndexObservations(right.TickObservations);

        foreach (ulong tick in SortedUnionTicks(lEntries, rEntries, lObs, rObs))
        {
            if (CompareEntryListsAtTick(tick, lEntries, rEntries, out DiffWitness? entryDiff))
                return entryDiff;

            bool hasL = lObs.TryGetValue(tick, out TickObservation a);
            bool hasR = rObs.TryGetValue(tick, out TickObservation b);
            if (hasL != hasR)
                return new DiffWitness(tick, SemanticPhase.TickEnd, "<tick>", $"Tick[{tick}] observation missing on one side.");
            if (hasL && a != b)
                return new DiffWitness(tick, SemanticPhase.TickEnd, "<tick>",
                    $"Tick[{tick}] mismatch: left=({a.ActiveThreatCount},{a.ActiveHostileProjectiles},{a.ViewportProjectedCount},{a.Score},{a.ProtectedStateDigest[..Math.Min(8, a.ProtectedStateDigest.Length)]}) vs right=({b.ActiveThreatCount},{b.ActiveHostileProjectiles},{b.ViewportProjectedCount},{b.Score},{b.ProtectedStateDigest[..Math.Min(8, b.ProtectedStateDigest.Length)]})");
        }
        return null;
    }

    private static DiffWitness? FindFirstProtectedDeviation(
        TidefrontSemanticTrace baseline,
        TidefrontSemanticTrace candidate,
        ulong windowStartTick)
    {
        var bEntries = GroupByTick(baseline.Entries);
        var cEntries = GroupByTick(candidate.Entries);
        var bObs = IndexObservations(baseline.TickObservations);
        var cObs = IndexObservations(candidate.TickObservations);

        foreach (ulong tick in SortedUnionTicks(bEntries, cEntries, bObs, cObs))
        {
            // Prefix [0, windowStartTick): every event and every tick-observation field must match identically.
            if (tick < windowStartTick)
            {
                if (CompareEntryListsAtTick(tick, bEntries, cEntries, out DiffWitness? entryDiff))
                    return entryDiff;

                bool hasB = bObs.TryGetValue(tick, out TickObservation a);
                bool hasC = cObs.TryGetValue(tick, out TickObservation b);
                if (hasB != hasC)
                    return new DiffWitness(tick, SemanticPhase.TickEnd, "<prefix_state>", $"Prefix observation missing at tick {tick}.");
                if (hasB && a != b)
                    return new DiffWitness(tick, SemanticPhase.TickEnd, "<prefix_state>",
                        $"Prefix tick state diverged at tick {tick}: threats {a.ActiveThreatCount}->{b.ActiveThreatCount}, proj {a.ActiveHostileProjectiles}->{b.ActiveHostileProjectiles}, vp {a.ViewportProjectedCount}->{b.ViewportProjectedCount}, score {a.Score}->{b.Score}, ids [{a.ActiveSpawnIdsCsv}]->[{b.ActiveSpawnIdsCsv}].");
            }
            else
            {
                // Inside W and tail: protected-state digest (locked turrets, ancestors, components, wave 1-2 scores) must never diverge.
                bool hasB = bObs.TryGetValue(tick, out TickObservation a);
                bool hasC = cObs.TryGetValue(tick, out TickObservation b);
                if (hasB != hasC)
                    return new DiffWitness(tick, SemanticPhase.TickEnd, "<protected_state>", $"Observation coverage diverged at tick {tick}.");
                if (hasB && a.ProtectedStateDigest != b.ProtectedStateDigest)
                    return new DiffWitness(tick, SemanticPhase.TickEnd, "<protected_state>",
                        $"ProtectedStateDigest diverged at tick {tick}: base={a.ProtectedStateDigest[..Math.Min(10, a.ProtectedStateDigest.Length)]} vs cand={b.ProtectedStateDigest[..Math.Min(10, b.ProtectedStateDigest.Length)]}");
            }
        }
        return null;
    }

    // Detects the earliest behavioral change strictly inside editable window [windowStartTick, windowEndTick), ignoring pure groupId label text.
    private static DiffWitness? FindFirstExpectedChange(
        TidefrontSemanticTrace baseline,
        TidefrontSemanticTrace candidate,
        ulong windowStartTick,
        ulong windowEndTick)
    {
        var bEntries = GroupByTick(baseline.Entries);
        var cEntries = GroupByTick(candidate.Entries);
        var bObs = IndexObservations(baseline.TickObservations);
        var cObs = IndexObservations(candidate.TickObservations);

        foreach (ulong tick in SortedUnionTicks(bEntries, cEntries, bObs, cObs))
        {
            if (tick < windowStartTick || tick >= windowEndTick) continue;

            bEntries.TryGetValue(tick, out List<SemanticTraceEntry>? bl);
            cEntries.TryGetValue(tick, out List<SemanticTraceEntry>? cl);
            int bn = bl?.Count ?? 0;
            int cn = cl?.Count ?? 0;
            int min = Math.Min(bn, cn);
            for (int i = 0; i < min; ++i)
            {
                if (!SameBehavioralEntry(bl![i], cl![i]))
                {
                    SemanticTraceEntry a = bl[i], b = cl[i];
                    return new DiffWitness(tick, b.Phase, b.LogicalEntityId,
                        $"Window change: base=({a.Tick},{a.LogicalEntityId},{a.EventKind}) vs cand=({b.Tick},{b.LogicalEntityId},{b.EventKind})");
                }
            }
            if (bn != cn)
            {
                SemanticTraceEntry extra = bn > cn ? bl![min] : cl![min];
                return new DiffWitness(tick, extra.Phase, extra.LogicalEntityId,
                    $"Window event count delta at tick {tick} ({bn} vs {cn}).");
            }

            if (bObs.TryGetValue(tick, out TickObservation bo) && cObs.TryGetValue(tick, out TickObservation co))
            {
                int prevBScore = tick > 0 && bObs.TryGetValue(tick - 1UL, out TickObservation pb) ? pb.Score : 0;
                int prevCScore = tick > 0 && cObs.TryGetValue(tick - 1UL, out TickObservation pc) ? pc.Score : 0;
                int bScoreDelta = bo.Score - prevBScore;
                int cScoreDelta = co.Score - prevCScore;
                if (bo.ActiveThreatCount != co.ActiveThreatCount ||
                    bo.ActiveHostileProjectiles != co.ActiveHostileProjectiles ||
                    bo.ViewportProjectedCount != co.ViewportProjectedCount ||
                    bScoreDelta != cScoreDelta ||
                    !string.Equals(bo.ActiveSpawnIdsCsv, co.ActiveSpawnIdsCsv, StringComparison.Ordinal))
                {
                    return new DiffWitness(tick, SemanticPhase.TickEnd, "<window_obs>",
                        $"Window observation delta at tick {tick}: threats {bo.ActiveThreatCount}->{co.ActiveThreatCount}, scoreDelta {bScoreDelta}->{cScoreDelta}");
                }
            }
        }
        return null;
    }

    private static bool SameBehavioralEntry(in SemanticTraceEntry a, in SemanticTraceEntry b)
    {
        if (a.Tick != b.Tick || a.Phase != b.Phase || a.SeqInPhase != b.SeqInPhase ||
            a.LogicalEntityId != b.LogicalEntityId || a.EventKind != b.EventKind)
            return false;
        if (a.EventKind == "spawn")
            return StripSpawnGroupLabel(a.CanonicalPayload) == StripSpawnGroupLabel(b.CanonicalPayload);
        return a.CanonicalPayload == b.CanonicalPayload;
    }

    // Spawn payload format is "waveId:groupId:lane"; strip label-only groupId when checking behavioral delta.
    private static string StripSpawnGroupLabel(string payload)
    {
        int first = payload.IndexOf(':');
        int last = payload.LastIndexOf(':');
        return first >= 0 && last > first ? payload[..first] + payload[last..] : payload;
    }

    private static bool CompareEntryListsAtTick(
        ulong tick,
        Dictionary<ulong, List<SemanticTraceEntry>> left,
        Dictionary<ulong, List<SemanticTraceEntry>> right,
        out DiffWitness? diff)
    {
        left.TryGetValue(tick, out List<SemanticTraceEntry>? ll);
        right.TryGetValue(tick, out List<SemanticTraceEntry>? rl);
        int ln = ll?.Count ?? 0;
        int rn = rl?.Count ?? 0;
        int n = Math.Min(ln, rn);
        for (int i = 0; i < n; ++i)
        {
            if (ll![i] != rl![i])
            {
                SemanticTraceEntry a = ll[i], b = rl[i];
                diff = new DiffWitness(tick, a.Phase, a.LogicalEntityId,
                    $"Entry mismatch at tick {tick}: left=({a.Phase},{a.LogicalEntityId},{a.EventKind},{a.CanonicalPayload}) vs right=({b.Phase},{b.LogicalEntityId},{b.EventKind},{b.CanonicalPayload})");
                return true;
            }
        }
        if (ln != rn)
        {
            SemanticTraceEntry extra = ln > rn ? ll![n] : rl![n];
            diff = new DiffWitness(tick, extra.Phase, extra.LogicalEntityId,
                $"Entry count mismatch at tick {tick}: {ln} vs {rn}.");
            return true;
        }
        diff = null;
        return false;
    }

    private static Dictionary<ulong, List<SemanticTraceEntry>> GroupByTick(IReadOnlyList<SemanticTraceEntry> entries)
    {
        var map = new Dictionary<ulong, List<SemanticTraceEntry>>();
        foreach (SemanticTraceEntry e in entries)
        {
            if (!map.TryGetValue(e.Tick, out List<SemanticTraceEntry>? list))
                map[e.Tick] = list = new List<SemanticTraceEntry>(4);
            list.Add(e);
        }
        return map;
    }

    private static Dictionary<ulong, TickObservation> IndexObservations(IReadOnlyList<TickObservation> obs)
    {
        var map = new Dictionary<ulong, TickObservation>(obs.Count);
        foreach (TickObservation o in obs) map[o.Tick] = o;
        return map;
    }

    private static List<ulong> SortedUnionTicks(
        Dictionary<ulong, List<SemanticTraceEntry>> a,
        Dictionary<ulong, List<SemanticTraceEntry>> b,
        Dictionary<ulong, TickObservation> c,
        Dictionary<ulong, TickObservation> d)
    {
        var set = new HashSet<ulong>(a.Count + b.Count + c.Count + d.Count);
        foreach (ulong t in a.Keys) set.Add(t);
        foreach (ulong t in b.Keys) set.Add(t);
        foreach (ulong t in c.Keys) set.Add(t);
        foreach (ulong t in d.Keys) set.Add(t);
        var list = new List<ulong>(set);
        list.Sort();
        return list;
    }
}

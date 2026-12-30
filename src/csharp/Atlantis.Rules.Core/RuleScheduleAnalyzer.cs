using System;
using System.Collections.Generic;
using System.Linq;

namespace Atlantis.Rules.Core;

// Pure deterministic schedule occupancy analyzer computing pulses, carryover peak concurrency, and interior breather gaps (Spec 0351 R1).
public static class RuleScheduleAnalyzer
{
    public static RuleScheduleAnalysis Analyze(RuleScheduleDocument schedule, RuleEditableWindow window)
    {
        ulong start = window.StartTick;
        ulong end = window.EndTick;
        if (end <= start)
        {
            return new RuleScheduleAnalysis(
                window.GroupId, start, end, 0, 0, Array.Empty<RulePulseInterval>(),
                0, start, null, Array.Empty<ulong>(), 0);
        }

        // Sweep-line events for all items overlapping [start, end), including pre-window carryover items.
        var deltas = new SortedDictionary<ulong, int>();
        var itemsAtTick = new Dictionary<ulong, int>();
        int windowItems = 0;

        foreach (RuleScheduleItem item in schedule.Items)
        {
            ulong dwell = item.MaxDwellTicks > 0 ? item.MaxDwellTicks : 1UL;
            ulong iStart = item.AtTick;
            // Overflow-safe interval overlap check against [start, end) without wrapping iStart + dwell.
            if (iStart >= end) continue;
            if (iStart < start && dwell <= start - iStart) continue;

            ulong clampedStart = Math.Max(iStart, start);
            ulong clampedEnd = dwell >= end - iStart ? end : iStart + dwell;
            deltas[clampedStart] = deltas.GetValueOrDefault(clampedStart) + 1;
            deltas[clampedEnd] = deltas.GetValueOrDefault(clampedEnd) - 1;

            if (item.GroupId == window.GroupId && item.AtTick >= start && item.AtTick < end)
            {
                windowItems++;
                itemsAtTick[item.AtTick] = itemsAtTick.GetValueOrDefault(item.AtTick) + 1;
            }
        }

        int maxPerTick = itemsAtTick.Count > 0 ? itemsAtTick.Values.Max() : 0;
        int curActive = 0, peakActive = 0;
        ulong peakTick = start;

        var pulses = new List<RulePulseInterval>();
        bool inPulse = false;
        ulong pulseStart = start;
        int pulsePeak = 0;

        foreach (KeyValuePair<ulong, int> ev in deltas)
        {
            ulong tick = ev.Key;
            int nextActive = curActive + ev.Value;
            if (!inPulse && nextActive > 0 && tick < end)
            {
                inPulse = true;
                pulseStart = tick;
                pulsePeak = nextActive;
            }
            else if (inPulse && nextActive > 0)
            {
                if (nextActive > pulsePeak) pulsePeak = nextActive;
            }
            else if (inPulse && nextActive <= 0)
            {
                int countInPulse = schedule.Items.Count(s =>
                    s.GroupId == window.GroupId && s.AtTick >= pulseStart && s.AtTick < tick);
                pulses.Add(new RulePulseInterval(pulses.Count + 1, pulseStart, tick, countInPulse, pulsePeak));
                inPulse = false;
                pulsePeak = 0;
            }

            curActive = nextActive;
            if (tick < end && curActive > peakActive)
            {
                peakActive = curActive;
                peakTick = tick;
            }
        }

        if (inPulse)
        {
            int countInPulse = schedule.Items.Count(s =>
                s.GroupId == window.GroupId && s.AtTick >= pulseStart && s.AtTick < end);
            pulses.Add(new RulePulseInterval(pulses.Count + 1, pulseStart, end, countInPulse, pulsePeak));
        }

        var breathers = new List<ulong>();
        for (int i = 0; i + 1 < pulses.Count; ++i)
        {
            ulong gap = pulses[i + 1].StartTick > pulses[i].EndTick
                ? pulses[i + 1].StartTick - pulses[i].EndTick
                : 0UL;
            breathers.Add(gap);
        }
        ulong? minBreather = breathers.Count > 0 ? breathers.Min() : null;

        return new RuleScheduleAnalysis(
            window.GroupId, start, end, windowItems, pulses.Count, pulses,
            peakActive, peakTick, minBreather, breathers, maxPerTick);
    }
}

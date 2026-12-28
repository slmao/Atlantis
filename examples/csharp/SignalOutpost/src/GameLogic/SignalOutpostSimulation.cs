using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Atlantis.Rules.Core;

namespace SignalOutpost.GameLogic;

public sealed record SignalOutpostRunResult(
    string TraceDigest,
    int TotalActivated,
    RuleScheduleAnalysis WindowAnalysis);

// Deterministic headless runtime consumer proving GameLogic uses Atlantis.Rules.Core directly without any Authoring assembly (Spec 0351 R4).
public static class SignalOutpostSimulation
{
    public static SignalOutpostRunResult RunHeadless(string projectDir)
    {
        RuleProtectionDocument prot = RuleDocumentCodec.LoadProtection(
            Path.Combine(projectDir, "gameplay", "protection", "baseline.protection.json"));
        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(
            Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json"));
        RuleScheduleAnalysis analysis = RuleScheduleAnalyzer.Analyze(sched, prot.EditableWindow);

        var sb = new StringBuilder(512);
        int activated = 0;
        foreach (RuleScheduleItem item in sched.Items)
        {
            activated++;
            sb.Append(item.AtTick).Append(':').Append(item.ItemId).Append(':').Append(item.GroupId).Append('\n');
        }
        sb.Append("peak=").Append(analysis.PeakConcurrentActive)
          .Append("@").Append(analysis.PeakTick)
          .Append("|pulses=").Append(analysis.PulseCount)
          .Append("|minB=").Append(analysis.MinInteriorBreatherTicks?.ToString() ?? "none");

        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
        return new SignalOutpostRunResult(digest, activated, analysis);
    }
}

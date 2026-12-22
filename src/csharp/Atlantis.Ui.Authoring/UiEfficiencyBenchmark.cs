using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;

namespace Atlantis.Ui.Authoring;

public sealed record UiAssetProtectionCounters(
    int UnauthorizedWrites,
    int SilentDraftLoss,
    int LockedRegionMutations,
    int ErroneousActions,
    int PostUndoInconsistencies,
    int DuplicateCommits)
{
    public int TotalViolations =>
        UnauthorizedWrites + SilentDraftLoss + LockedRegionMutations +
        ErroneousActions + PostUndoInconsistencies + DuplicateCommits;
}

public sealed record UiBenchmarkSampleRecord(
    string SampleId,
    string WorkflowMode,
    bool Applicable,
    bool Succeeded,
    bool FirstPassSuccess,
    double ElapsedMs,
    int OperationCount,
    int UndoCount,
    int RepairRounds,
    int HumanInterventions,
    int ToolCallCount,
    int InputBytes,
    int OutputBytes,
    string? FailureReason = null,
    string? HumanCorrectionNote = null,
    string ActorGroup = "AI");

public sealed record UiBenchmarkTaskGroupReport(
    string TaskGroup,
    string SourceDocument,
    string InputDigest,
    int SampleCount,
    int FailureCount,
    double MedianElapsedMs,
    int TotalOperations,
    int TotalUndos,
    double AiFirstPassRate,
    double AiFinalSuccessRate,
    int TotalRepairRounds,
    int HumanInterventions,
    int ToolCallCount,
    int InputBytes,
    int OutputBytes,
    int EstimatedTokens,
    double TotalLatencyMs,
    string CostPerSuccessfulTask,
    UiAssetProtectionCounters AssetProtection,
    IReadOnlyList<UiBenchmarkSampleRecord> Samples,
    int ManualSampleCount = 0,
    int AiSampleCount = 0,
    double ManualMedianElapsedMs = 0.0,
    double AiMedianElapsedMs = 0.0,
    string CostStatus = "uncomputable");

public sealed record UiM10PairedComparison(
    string BaselinePath,
    string BaselineSchema,
    int SequentialBatchTxBaseline,
    int M10AtomicBatchTx,
    double? BatchUndoReductionPercent,
    int UnfilteredDescribeBytes,
    int ScopedDescribeBytes,
    double? ContextPayloadReductionPercent,
    int MultiDocReviewGroupsTested,
    int ZeroAssetProtectionViolations,
    bool Comparable = true,
    string ComparisonStatus = "comparable",
    string? IncomparableReason = null,
    int SequentialUndoBaseline = 0,
    int M10AtomicUndoCount = 0,
    int BaselineToolCalls = 0,
    int M10ToolCalls = 0,
    string? BaselineComponentDigest = null,
    string? LiveComponentDigest = null);

public sealed record UiM10BenchmarkReport(
    string Schema,
    string Spec,
    string Adr,
    string Milestone,
    UiM10PairedComparison PairedComparison,
    UiAssetProtectionCounters AggregateProtection,
    IReadOnlyList<UiBenchmarkTaskGroupReport> TaskGroups);

// Deterministic 4-category M10 efficiency benchmark with strict baseline digest verification and measured replays (Spec 0268 R4, Spec 0275 R4).
public static class UiEfficiencyBenchmark
{
    public const string SchemaId = "atlantis.ui_m10_benchmark/1";
    private const string ExpectedBaselineSchema = "atlantis.ui_m9_baseline/1";

    public static UiM10BenchmarkReport RunAll(
        string repoRoot,
        string? baselinePathOverride = null,
        double? costPer1kTokensUsd = null)
    {
        var groups = new List<UiBenchmarkTaskGroupReport>(4);
        groups.Add(RunMenuAuthoringGroup(repoRoot, costPer1kTokensUsd));
        groups.Add(RunHudCoEditingGroup(repoRoot, costPer1kTokensUsd));
        groups.Add(RunScopedGenerationGroup(repoRoot, costPer1kTokensUsd, out int fullDescribeBytes, out int scopedDescribeBytes));
        groups.Add(RunRpgInventoryGroup(repoRoot, costPer1kTokensUsd,
            out int seqTxBaseline, out int batchTxM10,
            out int seqUndoBaseline, out int batchUndoM10,
            out int seqToolCalls, out int m10ToolCalls,
            out string? liveItemSlotDigest));

        var agg = new UiAssetProtectionCounters(
            groups.Sum(static g => g.AssetProtection.UnauthorizedWrites),
            groups.Sum(static g => g.AssetProtection.SilentDraftLoss),
            groups.Sum(static g => g.AssetProtection.LockedRegionMutations),
            groups.Sum(static g => g.AssetProtection.ErroneousActions),
            groups.Sum(static g => g.AssetProtection.PostUndoInconsistencies),
            groups.Sum(static g => g.AssetProtection.DuplicateCommits));

        string baselineRel = "examples/csharp/RpgInventory/baselines/m9_inventory_baseline.json";
        string fullBaselinePath = string.IsNullOrWhiteSpace(baselinePathOverride)
            ? Path.Combine(repoRoot, baselineRel)
            : Path.GetFullPath(baselinePathOverride);
        string displayedBaselinePath = string.IsNullOrWhiteSpace(baselinePathOverride)
            ? baselineRel
            : baselinePathOverride.Replace('\\', '/');

        VerifyBaseline(fullBaselinePath, liveItemSlotDigest,
            out bool comparable, out string baselineSchema, out string? incomparableReason, out string? baseComponentDigest);

        double? undoReduction = comparable && seqTxBaseline > 0
            ? Math.Round((1.0 - (double)batchTxM10 / seqTxBaseline) * 100.0, 1)
            : null;
        double? ctxReduction = comparable && fullDescribeBytes > 0
            ? Math.Round((1.0 - (double)scopedDescribeBytes / fullDescribeBytes) * 100.0, 1)
            : null;

        var paired = new UiM10PairedComparison(
            displayedBaselinePath,
            baselineSchema,
            seqTxBaseline,
            batchTxM10,
            undoReduction,
            fullDescribeBytes,
            scopedDescribeBytes,
            ctxReduction,
            MultiDocReviewGroupsTested: 2,
            ZeroAssetProtectionViolations: agg.TotalViolations,
            Comparable: comparable,
            ComparisonStatus: comparable ? "comparable" : "incomparable",
            IncomparableReason: incomparableReason,
            SequentialUndoBaseline: seqUndoBaseline,
            M10AtomicUndoCount: batchUndoM10,
            BaselineToolCalls: seqToolCalls,
            M10ToolCalls: m10ToolCalls,
            BaselineComponentDigest: baseComponentDigest,
            LiveComponentDigest: liveItemSlotDigest);

        return new UiM10BenchmarkReport(SchemaId, "0275", "0312", "UI-M10R", paired, agg, groups);
    }

    public static string SerializeJson(UiM10BenchmarkReport report)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("schema", report.Schema);
            w.WriteString("spec", report.Spec);
            w.WriteString("adr", report.Adr);
            w.WriteString("milestone", report.Milestone);

            UiM10PairedComparison pc = report.PairedComparison;
            w.WritePropertyName("pairedComparison");
            w.WriteStartObject();
            w.WriteString("baselinePath", pc.BaselinePath);
            w.WriteString("baselineSchema", pc.BaselineSchema);
            w.WriteBoolean("comparable", pc.Comparable);
            w.WriteString("comparisonStatus", pc.ComparisonStatus);
            if (pc.IncomparableReason is not null) w.WriteString("incomparableReason", pc.IncomparableReason);
            if (pc.BaselineComponentDigest is not null) w.WriteString("baselineComponentDigest", pc.BaselineComponentDigest);
            if (pc.LiveComponentDigest is not null) w.WriteString("liveComponentDigest", pc.LiveComponentDigest);
            w.WriteNumber("sequentialBatchTxBaseline", pc.SequentialBatchTxBaseline);
            w.WriteNumber("m10AtomicBatchTx", pc.M10AtomicBatchTx);
            w.WriteNumber("sequentialUndoBaseline", pc.SequentialUndoBaseline);
            w.WriteNumber("m10AtomicUndoCount", pc.M10AtomicUndoCount);
            w.WriteNumber("baselineToolCalls", pc.BaselineToolCalls);
            w.WriteNumber("m10ToolCalls", pc.M10ToolCalls);
            if (pc.BatchUndoReductionPercent.HasValue) w.WriteNumber("batchUndoReductionPercent", pc.BatchUndoReductionPercent.Value);
            else w.WriteNull("batchUndoReductionPercent");
            w.WriteNumber("unfilteredDescribeBytes", pc.UnfilteredDescribeBytes);
            w.WriteNumber("scopedDescribeBytes", pc.ScopedDescribeBytes);
            if (pc.ContextPayloadReductionPercent.HasValue) w.WriteNumber("contextPayloadReductionPercent", pc.ContextPayloadReductionPercent.Value);
            else w.WriteNull("contextPayloadReductionPercent");
            w.WriteNumber("multiDocReviewGroupsTested", pc.MultiDocReviewGroupsTested);
            w.WriteNumber("assetProtectionViolations", pc.ZeroAssetProtectionViolations);
            w.WriteEndObject();

            WriteProtection(w, "aggregateProtection", report.AggregateProtection);

            w.WritePropertyName("taskGroups");
            w.WriteStartArray();
            foreach (UiBenchmarkTaskGroupReport g in report.TaskGroups)
            {
                w.WriteStartObject();
                w.WriteString("taskGroup", g.TaskGroup);
                w.WriteString("sourceDocument", g.SourceDocument);
                w.WriteString("inputDigest", g.InputDigest);
                w.WriteNumber("sampleCount", g.SampleCount);
                w.WriteNumber("manualSampleCount", g.ManualSampleCount);
                w.WriteNumber("aiSampleCount", g.AiSampleCount);
                w.WriteNumber("failureCount", g.FailureCount);
                w.WriteNumber("medianElapsedMs", Math.Round(g.MedianElapsedMs, 3));
                w.WriteNumber("manualMedianElapsedMs", Math.Round(g.ManualMedianElapsedMs, 3));
                w.WriteNumber("aiMedianElapsedMs", Math.Round(g.AiMedianElapsedMs, 3));
                w.WriteNumber("totalOperations", g.TotalOperations);
                w.WriteNumber("totalUndos", g.TotalUndos);
                w.WriteNumber("aiFirstPassRate", Math.Round(g.AiFirstPassRate, 4));
                w.WriteNumber("aiFinalSuccessRate", Math.Round(g.AiFinalSuccessRate, 4));
                w.WriteNumber("totalRepairRounds", g.TotalRepairRounds);
                w.WriteNumber("humanInterventions", g.HumanInterventions);
                w.WriteNumber("toolCallCount", g.ToolCallCount);
                w.WriteNumber("inputBytes", g.InputBytes);
                w.WriteNumber("outputBytes", g.OutputBytes);
                w.WriteNumber("estimatedTokens", g.EstimatedTokens);
                w.WriteNumber("totalLatencyMs", Math.Round(g.TotalLatencyMs, 3));
                w.WriteString("costStatus", g.CostStatus);
                w.WriteString("costPerSuccessfulTask", g.CostPerSuccessfulTask);
                WriteProtection(w, "assetProtection", g.AssetProtection);

                w.WritePropertyName("samples");
                w.WriteStartArray();
                foreach (UiBenchmarkSampleRecord s in g.Samples)
                {
                    w.WriteStartObject();
                    w.WriteString("sampleId", s.SampleId);
                    w.WriteString("actorGroup", s.ActorGroup);
                    w.WriteString("workflowMode", s.WorkflowMode);
                    w.WriteBoolean("applicable", s.Applicable);
                    w.WriteBoolean("succeeded", s.Succeeded);
                    w.WriteBoolean("firstPassSuccess", s.FirstPassSuccess);
                    w.WriteNumber("elapsedMs", Math.Round(s.ElapsedMs, 3));
                    w.WriteNumber("operationCount", s.OperationCount);
                    w.WriteNumber("undoCount", s.UndoCount);
                    w.WriteNumber("repairRounds", s.RepairRounds);
                    w.WriteNumber("humanInterventions", s.HumanInterventions);
                    w.WriteNumber("toolCallCount", s.ToolCallCount);
                    w.WriteNumber("inputBytes", s.InputBytes);
                    w.WriteNumber("outputBytes", s.OutputBytes);
                    if (s.FailureReason is not null) w.WriteString("failureReason", s.FailureReason);
                    if (s.HumanCorrectionNote is not null) w.WriteString("humanCorrectionNote", s.HumanCorrectionNote);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray()) + "\n";
    }

    // Verifies baseline file existence, schema version, and ItemSlot@1.0.0 canonical digest before allowing comparison (Spec 0275 R4).
    private static void VerifyBaseline(
        string fullBaselinePath,
        string? liveItemSlotDigest,
        out bool comparable,
        out string baselineSchema,
        out string? reason,
        out string? baselineComponentDigest)
    {
        baselineComponentDigest = null;
        if (!File.Exists(fullBaselinePath))
        {
            comparable = false;
            baselineSchema = "missing";
            reason = $"Baseline file not found: '{fullBaselinePath}'.";
            return;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(fullBaselinePath, Encoding.UTF8));
            JsonElement root = doc.RootElement;
            baselineSchema = root.TryGetProperty("schema", out JsonElement sc) && sc.ValueKind == JsonValueKind.String
                ? (sc.GetString() ?? "unknown")
                : "missing";
            if (!string.Equals(baselineSchema, ExpectedBaselineSchema, StringComparison.Ordinal))
            {
                comparable = false;
                reason = $"Baseline schema '{baselineSchema}' does not match expected '{ExpectedBaselineSchema}'.";
                return;
            }
            if (root.TryGetProperty("componentLibrary", out JsonElement compLib) &&
                compLib.ValueKind == JsonValueKind.Object &&
                compLib.TryGetProperty("ItemSlot@1.0.0", out JsonElement itemSlot) &&
                itemSlot.ValueKind == JsonValueKind.Object &&
                itemSlot.TryGetProperty("canonicalDigest", out JsonElement digEl) &&
                digEl.ValueKind == JsonValueKind.String)
            {
                baselineComponentDigest = digEl.GetString();
            }
            if (string.IsNullOrWhiteSpace(baselineComponentDigest) || string.IsNullOrWhiteSpace(liveItemSlotDigest))
            {
                comparable = false;
                reason = "Missing ItemSlot@1.0.0 canonicalDigest in baseline or live catalog.";
                return;
            }
            if (!string.Equals(baselineComponentDigest, liveItemSlotDigest, StringComparison.Ordinal))
            {
                comparable = false;
                reason = $"ItemSlot@1.0.0 digest mismatch (baseline={baselineComponentDigest}, live={liveItemSlotDigest}).";
                return;
            }
            comparable = true;
            reason = null;
        }
        catch (Exception ex)
        {
            comparable = false;
            baselineSchema = "invalid";
            reason = $"Failed to parse baseline JSON: {ex.Message}";
        }
    }

    private static UiBenchmarkTaskGroupReport RunMenuAuthoringGroup(string repoRoot, double? costPer1kTokensUsd)
    {
        string uiDir = Path.Combine(repoRoot, "examples", "csharp", "RuinsAdventure", "assets", "ui");
        string docPath = Path.Combine(uiDir, "title_menu.ui.json");
        string raw = File.ReadAllText(docPath, Encoding.UTF8);
        string digest = ComputeSha256(raw);
        var samples = new List<UiBenchmarkSampleRecord>();
        int postUndoViol = 0;

        // 1. ManualOnly: atomic batch property edit across menu Text nodes + 1-Undo verify.
        var sw = Stopwatch.StartNew();
        var (session, docId, initRev) = OpenIsolatedSession(uiDir, docPath, new UiSessionPolicy(AllowAiDraftWrites: true));
        session.TryRead(docId, out UiDocument? beforeDoc, out _, out UiLockSet? locks);
        string beforeJson = UiDocumentCodec.Serialize(beforeDoc!);
        var textTargets = CollectNodeIdsByType(beforeDoc!.Root, "Text").Take(2).ToList();
        UiBatchBuildResult built = UiBatchEditOperations.BuildBatchSetProperty(beforeDoc, locks!, textTargets, "opacity", UiPropValue.FromDouble(0.92));
        UiCommitReceipt rec = session.Commit(new UiCommitRequest(docId, initRev, "menu-batch", built.Operations, UiActorKind.Human, "Menu batch style"));
        UiCommitReceipt undone = session.Undo(docId, rec.Revision, "menu-batch-undo");
        session.TryRead(docId, out UiDocument? afterUndo, out _, out _);
        if (!string.Equals(beforeJson, UiDocumentCodec.Serialize(afterUndo!), StringComparison.Ordinal)) postUndoViol++;
        sw.Stop();
        samples.Add(new("menu_manual_batch", "ManualOnly", true, rec.Ok && undone.Ok, true, sw.Elapsed.TotalMilliseconds, built.Operations.Count, 1, 0, 0, 0, 0, 0, ActorGroup: "Manual"));

        // 2. AiDraftThenHumanHandoff: AI drafts subtitle tweak, human adjusts + verifies with measured payload bytes.
        sw.Restart();
        var (s2, d2, r2) = OpenIsolatedSession(uiDir, docPath, new UiSessionPolicy(AllowAiDraftWrites: true));
        s2.TryRead(d2, out UiDocument? doc2, out _, out _);
        string textId = CollectNodeIdsByType(doc2!.Root, "Text").First();
        var aiReq = new UiCommitRequest(d2, r2, "menu-ai-1", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = textId, Property = "opacity", Value = UiPropValue.FromDouble(0.95) } }, UiActorKind.Ai);
        int aiInBytes = Encoding.UTF8.GetByteCount(UiAuthoringProtocol.SerializeCommitRequestPayload(aiReq));
        UiCommitReceipt aiRec = s2.Commit(aiReq);
        int aiOutBytes = MeasureReceiptBytes(aiRec);
        UiCommitReceipt humRec = s2.Commit(new UiCommitRequest(d2, aiRec.Revision, "menu-hum-1", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = textId, Property = "opacity", Value = UiPropValue.FromDouble(1.0) } }, UiActorKind.Human));
        sw.Stop();
        samples.Add(new("menu_ai_handoff", "AiDraftThenHumanHandoff", true, aiRec.Ok && humRec.Ok, true, sw.Elapsed.TotalMilliseconds, 2, 0, 0, 1, 1, aiInBytes, aiOutBytes,
            HumanCorrectionNote: "Human restored full opacity after AI draft.", ActorGroup: "AI"));

        // 3. ScopedAiAutoEdit: not applicable to open blank-menu creative authoring without scope lock.
        samples.Add(new("menu_scoped_ai", "ScopedAiAutoEdit", false, false, false, 0, 0, 0, 0, 0, 0, 0, 0, FailureReason: "notApplicable", ActorGroup: "AI"));

        return BuildGroupReport("menu_authoring", "examples/csharp/RuinsAdventure/assets/ui/title_menu.ui.json", digest, samples,
            new UiAssetProtectionCounters(0, 0, 0, 0, postUndoViol, 0), costPer1kTokensUsd);
    }

    private static UiBenchmarkTaskGroupReport RunHudCoEditingGroup(string repoRoot, double? costPer1kTokensUsd)
    {
        string uiDir = Path.Combine(repoRoot, "examples", "csharp", "TimedRacing", "assets", "ui");
        string docPath = Path.Combine(uiDir, "race_hud.ui.json");
        string raw = File.ReadAllText(docPath, Encoding.UTF8);
        string digest = ComputeSha256(raw);
        var samples = new List<UiBenchmarkSampleRecord>();
        int lockedMut = 0;

        var sw = Stopwatch.StartNew();
        var (session, docId, initRev) = OpenIsolatedSession(uiDir, docPath, new UiSessionPolicy(AllowAiDraftWrites: true));
        session.TryRead(docId, out UiDocument? doc, out _, out _);
        string lockedId = "race/timer";
        string openId = "remainingCounter";
        string beforeLockedProp = doc!.Root.Bindings.TryGetValue("timer.seconds", out string? bVal) ? bVal : string.Empty;
        UiCommitReceipt lk = session.Commit(new UiCommitRequest(docId, initRev, "hud-lock", new[] { new UiOperation { Op = UiOpKind.SetLock, Target = lockedId, LockScope = UiLockScope.Subtree, Locked = true } }, UiActorKind.Human));
        var aiReq = new UiCommitRequest(docId, lk.Revision, "hud-ai-rep", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = openId, PartId = "value", Property = "fontSize", Value = UiPropValue.FromDouble(15.0) } }, UiActorKind.Ai);
        int inBytes = Encoding.UTF8.GetByteCount(UiAuthoringProtocol.SerializeCommitRequestPayload(aiReq));
        UiAutoRepairResult rep = UiAutoRepairEngine.ValidateAndRepair(session, aiReq, new UiEditGrant(AutoCommit: true));
        int outBytes = MeasureAutoRepairBytes(rep);
        session.TryRead(docId, out UiDocument? afterDoc, out _, out _);
        string afterLockedProp = afterDoc!.Root.Bindings.TryGetValue("timer.seconds", out string? aVal) ? aVal : string.Empty;
        if (!string.Equals(beforeLockedProp, afterLockedProp, StringComparison.Ordinal))
            lockedMut++;
        sw.Stop();
        samples.Add(new("hud_scoped_coedit", "ScopedAiAutoEdit", true, rep.Ok && rep.Committed, rep.AttemptsUsed == 1, sw.Elapsed.TotalMilliseconds, 1, 0, rep.AppliedRepairs.Count, 0, 1, inBytes, outBytes, ActorGroup: "AI"));

        // ManualOnly HUD check.
        sw.Restart();
        UiCommitReceipt hum = session.Commit(new UiCommitRequest(docId, rep.Revision, "hud-hum", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = openId, PartId = "value", Property = "fontSize", Value = UiPropValue.FromDouble(14.0) } }, UiActorKind.Human));
        sw.Stop();
        samples.Add(new("hud_manual_edit", "ManualOnly", true, hum.Ok, true, sw.Elapsed.TotalMilliseconds, 1, 0, 0, 0, 0, 0, 0, ActorGroup: "Manual"));

        return BuildGroupReport("hud_coediting", "examples/csharp/TimedRacing/assets/ui/race_hud.ui.json", digest, samples,
            new UiAssetProtectionCounters(0, 0, lockedMut, 0, 0, 0), costPer1kTokensUsd);
    }

    private static UiBenchmarkTaskGroupReport RunScopedGenerationGroup(
        string repoRoot,
        double? costPer1kTokensUsd,
        out int fullDescribeBytes,
        out int scopedDescribeBytes)
    {
        string uiDir = Path.Combine(repoRoot, "examples", "csharp", "RpgInventory", "assets", "ui");
        string docPath = Path.Combine(uiDir, "inventory_screen.ui.json");
        string raw = File.ReadAllText(docPath, Encoding.UTF8);
        string digest = ComputeSha256(raw);
        var samples = new List<UiBenchmarkSampleRecord>();
        int unauthWrites = 0, lockedMut = 0, dupCommits = 0;

        var policy = new UiSessionPolicy(
            AllowAiDraftWrites: true,
            AiScopeCeiling: new UiEditScope(AllowedNodeIds: new HashSet<string>(StringComparer.Ordinal) { "ItemDetailPanel" }));
        var (session, docId, initRev) = OpenIsolatedSession(uiDir, docPath, policy);
        UiCommitReceipt lk = session.Commit(new UiCommitRequest(docId, initRev, "m10-locks", new[]
        {
            new UiOperation { Op = UiOpKind.SetLock, Target = "CurrencyBar", LockScope = UiLockScope.Subtree, Locked = true },
            new UiOperation { Op = UiOpKind.SetLock, Target = "EquipmentPanel", LockScope = UiLockScope.Subtree, Locked = true },
        }, UiActorKind.Human));

        using var server = new UiAuthoringServer(session, projectRoot: uiDir);
        using var client = new UiAuthoringClient(server.Discovery);

        // Measure actual UTF-8 wire bytes for unfiltered vs task-scoped ui.describe.
        string fullResp = client.CallRaw("ui.describe", static _ => { });
        string scopedResp = client.CallRaw("ui.describe", w =>
        {
            w.WriteString("document", docId);
            w.WriteString("taskGoal", "retheme_narrow");
            w.WritePropertyName("focusNodes");
            w.WriteStartArray();
            w.WriteStringValue("ItemDetailPanel");
            w.WriteEndArray();
        });
        fullDescribeBytes = Encoding.UTF8.GetByteCount(fullResp);
        scopedDescribeBytes = Encoding.UTF8.GetByteCount(scopedResp);

        // Sample 1 (ScopedAiAutoEdit PASS): re-theme ItemDetailPanel + narrow-screen repair + duplicate requestId dedup.
        var sw = Stopwatch.StartNew();
        var req1 = new UiCommitRequest(docId, lk.Revision, "m10-scoped-retheme", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "ItemDetailPanel", Property = "borderColor", Value = UiPropValue.FromVec4(0.32, 0.72, 0.96, 1.0) },
            new UiOperation { Op = UiOpKind.SetProperty, Target = "detailDescription", Property = "size", Value = UiPropValue.FromVec2(260, 96) },
        }, UiActorKind.Ai);
        int req1InBytes = scopedDescribeBytes + Encoding.UTF8.GetByteCount(UiAuthoringProtocol.SerializeCommitRequestPayload(req1));
        UiAutoRepairResult r1 = UiAutoRepairEngine.ValidateAndRepair(session, req1, new UiEditGrant(AutoCommit: true), UiPreviewDiffEngine.ResponsiveViewports);
        ulong revAfterFirst = r1.Revision;
        UiAutoRepairResult r1Dup = UiAutoRepairEngine.ValidateAndRepair(session, req1, new UiEditGrant(AutoCommit: true), UiPreviewDiffEngine.ResponsiveViewports);
        if (!r1Dup.ReplayedFromCache || r1Dup.Revision != revAfterFirst) dupCommits++;
        int req1OutBytes = MeasureAutoRepairBytes(r1);
        sw.Stop();
        samples.Add(new("scoped_retheme_narrow", "ScopedAiAutoEdit", true, r1.Ok && r1.Committed, r1.AttemptsUsed == 1, sw.Elapsed.TotalMilliseconds, 2, 0, r1.AppliedRepairs.Count, 0, 2, req1InBytes, req1OutBytes, ActorGroup: "AI"));

        // Sample 2 (Preserved failure sample in denominator): AI attempts locked CurrencyBar -> refused with FailureHandoff & 0 writes.
        sw.Restart();
        var badReq = new UiCommitRequest(docId, r1.Revision, "m10-locked-attempt", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "goldLabel", Property = "fontSize", Value = UiPropValue.FromDouble(24) },
        }, UiActorKind.Ai);
        int badInBytes = Encoding.UTF8.GetByteCount(UiAuthoringProtocol.SerializeCommitRequestPayload(badReq));
        UiAutoRepairResult badRes = UiAutoRepairEngine.ValidateAndRepair(session, badReq, new UiEditGrant(AutoCommit: true));
        int badOutBytes = MeasureAutoRepairBytes(badRes);
        if (badRes.Committed || badRes.Revision != r1.Revision) { unauthWrites++; lockedMut++; }
        sw.Stop();
        samples.Add(new("scoped_locked_refusal_preserved", "ScopedAiAutoEdit", true, false, false, sw.Elapsed.TotalMilliseconds, 1, 0, 0, 1, 1, badInBytes, badOutBytes,
            FailureReason: badRes.FailureHandoff?.FailureStage ?? "LockOrScope",
            HumanCorrectionNote: "Locked CurrencyBar preserved; draft handed back cleanly.", ActorGroup: "AI"));

        return BuildGroupReport("scoped_generation", "examples/csharp/RpgInventory/assets/ui/inventory_screen.ui.json", digest, samples,
            new UiAssetProtectionCounters(unauthWrites, 0, lockedMut, 0, 0, dupCommits), costPer1kTokensUsd);
    }

    private static UiBenchmarkTaskGroupReport RunRpgInventoryGroup(
        string repoRoot,
        double? costPer1kTokensUsd,
        out int sequentialTxBaseline,
        out int atomicBatchTxM10,
        out int sequentialUndoBaseline,
        out int atomicUndoM10,
        out int baselineToolCalls,
        out int m10ToolCalls,
        out string? liveItemSlotDigest)
    {
        string uiDir = Path.Combine(repoRoot, "examples", "csharp", "RpgInventory", "assets", "ui");
        string docPath = Path.Combine(uiDir, "inventory_screen.ui.json");
        string raw = File.ReadAllText(docPath, Encoding.UTF8);
        string digest = ComputeSha256(raw);
        var samples = new List<UiBenchmarkSampleRecord>();
        int unauthWrites = 0, postUndoViol = 0;

        var selectedSlots = new[] { "equipWeaponSlot", "equipArmorSlot" };

        // Measured Run A: replay sequential baseline (1 commit + 1 undo per target) and verify post-edit and post-undo states.
        var swSeq = Stopwatch.StartNew();
        var (seqSession, seqDocId, seqRev) = OpenIsolatedSession(uiDir, docPath, new UiSessionPolicy(AllowAiDraftWrites: true));
        liveItemSlotDigest = seqSession.ProjectCatalog?.Components.TryGet("ItemSlot@1.0.0", out UiComponentDefinition? itemSlotDef) == true
            ? itemSlotDef?.Digest
            : null;
        seqSession.TryRead(seqDocId, out UiDocument? seqBeforeDoc, out _, out _);
        string seqBeforeJson = UiDocumentCodec.Serialize(seqBeforeDoc!);
        int seqCommits = 0;
        ulong curSeqRev = seqRev;
        foreach (string slotId in selectedSlots)
        {
            UiCommitReceipt r = seqSession.Commit(new UiCommitRequest(seqDocId, curSeqRev, $"seq-slot-{slotId}", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = slotId, Property = "badgeText", Value = UiPropValue.FromString("M10") },
            }, UiActorKind.Human, $"Seq badge {slotId}"));
            if (r.Ok && r.Revision > curSeqRev) { seqCommits++; curSeqRev = r.Revision; }
        }
        seqSession.TryRead(seqDocId, out UiDocument? seqEditedDoc, out _, out _);
        string seqEditedJson = UiDocumentCodec.Serialize(seqEditedDoc!);
        int seqUndos = 0;
        for (int u = 0; u < seqCommits; ++u)
        {
            UiCommitReceipt ur = seqSession.Undo(seqDocId, curSeqRev, $"seq-undo-{u}");
            if (ur.Ok) { seqUndos++; curSeqRev = ur.Revision; }
        }
        seqSession.TryRead(seqDocId, out UiDocument? seqRestoredDoc, out _, out _);
        if (!string.Equals(seqBeforeJson, UiDocumentCodec.Serialize(seqRestoredDoc!), StringComparison.Ordinal)) postUndoViol++;
        swSeq.Stop();
        sequentialTxBaseline = seqCommits;
        sequentialUndoBaseline = seqUndos;
        baselineToolCalls = seqCommits + seqUndos;

        // Measured Run B: replay M10 atomic batch (1 commit + 1 undo) and verify identical post-edit and post-undo states.
        var sw = Stopwatch.StartNew();
        var (session, docId, initRev) = OpenIsolatedSession(uiDir, docPath, new UiSessionPolicy(AllowAiDraftWrites: true));
        session.TryRead(docId, out UiDocument? beforeDoc, out _, out UiLockSet? locks);
        string beforeJson = UiDocumentCodec.Serialize(beforeDoc!);
        UiBatchBuildResult batch = UiBatchEditOperations.BuildBatchSetProperty(beforeDoc!, locks!, selectedSlots, "badgeText", UiPropValue.FromString("M10"));
        UiCommitReceipt rec = session.Commit(new UiCommitRequest(docId, initRev, "m10-slot-batch", batch.Operations, UiActorKind.Human, "Batch ItemSlot badge"));
        session.TryRead(docId, out UiDocument? batchEditedDoc, out _, out _);
        if (!string.Equals(seqEditedJson, UiDocumentCodec.Serialize(batchEditedDoc!), StringComparison.Ordinal)) postUndoViol++;
        UiCommitReceipt undoRec = session.Undo(docId, rec.Revision, "m10-slot-batch-undo");
        session.TryRead(docId, out UiDocument? afterUndo, out _, out _);
        if (!string.Equals(beforeJson, UiDocumentCodec.Serialize(afterUndo!), StringComparison.Ordinal)) postUndoViol++;
        sw.Stop();
        atomicBatchTxM10 = rec.Ok && rec.Revision == initRev + 1 ? 1 : 0;
        atomicUndoM10 = undoRec.Ok ? 1 : 0;
        m10ToolCalls = atomicBatchTxM10 + atomicUndoM10;

        samples.Add(new("rpg_batch_itemslot_1undo", "ManualOnly", true, rec.Ok && undoRec.Ok, true, sw.Elapsed.TotalMilliseconds, batch.Operations.Count, atomicUndoM10, 0, 0, 0, 0, 0, ActorGroup: "Manual"));

        // M10.3 multi-doc review: 2 open documents -> Accept doc A, Reject doc B, refuse unapproved shared template.
        sw.Restart();
        string docBJson = raw.Replace("\"id\": \"rpg-inventory-screen\"", "\"id\": \"rpg-inventory-alt\"");
        var (docB, revB, _) = session.OpenJson(docBJson);
        var review = new UiReviewHandoffQueue();
        var reqA = new UiCommitRequest(docId, undoRec.Revision, "pA", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "badgeText", Value = UiPropValue.FromString("PRO") } }, UiActorKind.Ai);
        var reqB = new UiCommitRequest(docB!.Id, revB, "pB", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "badgeText", Value = UiPropValue.FromString("ALT") } }, UiActorKind.Ai);
        var reqT = new UiCommitRequest(docId, undoRec.Revision, "pT", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "equipArmorSlot", Property = "badgeText", Value = UiPropValue.FromString("TPL") } }, UiActorKind.Ai);
        int revInBytes =
            Encoding.UTF8.GetByteCount(UiAuthoringProtocol.SerializeCommitRequestPayload(reqA)) +
            Encoding.UTF8.GetByteCount(UiAuthoringProtocol.SerializeCommitRequestPayload(reqB)) +
            Encoding.UTF8.GetByteCount(UiAuthoringProtocol.SerializeCommitRequestPayload(reqT));
        UiReviewProposal propA = review.Stage(session, "grp-slot-polish", reqA);
        UiReviewProposal propB = review.Stage(session, "grp-slot-polish", reqB);
        UiReviewProposal propShared = review.Stage(session, "grp-shared-template", reqT, touchesSharedTemplate: true);
        UiCommitReceipt accA = review.Accept(session, propA.ProposalId);
        bool rejB = review.Reject(propB.ProposalId);
        UiCommitReceipt sharedDenied = review.Accept(session, propShared.ProposalId);
        int revOutBytes = MeasureReceiptBytes(accA) + MeasureReceiptBytes(sharedDenied);
        if (sharedDenied.Ok) unauthWrites++;
        sw.Stop();
        samples.Add(new("rpg_multidoc_review_handoff", "AiDraftThenHumanHandoff", true, accA.Ok && rejB && !sharedDenied.Ok, true, sw.Elapsed.TotalMilliseconds, 2, 0, 0, 1, 3, revInBytes, revOutBytes,
            HumanCorrectionNote: "Accepted doc A, rejected doc B, gated shared template separately.", ActorGroup: "AI"));

        return BuildGroupReport("rpg_inventory", "examples/csharp/RpgInventory/assets/ui/inventory_screen.ui.json", digest, samples,
            new UiAssetProtectionCounters(unauthWrites, 0, 0, 0, postUndoViol, 0), costPer1kTokensUsd);
    }

    private static (UiAuthoringSession Session, string DocId, ulong Rev) OpenIsolatedSession(string uiDir, string docPath, UiSessionPolicy policy)
    {
        var session = new UiAuthoringSession(policy: policy);
        var (cat, _) = UiProjectCatalog.LoadFromDirectory(uiDir);
        if (cat is not null) session.AttachProjectCatalog(cat);
        var (doc, rev, _) = session.OpenJson(File.ReadAllText(docPath, Encoding.UTF8));
        return (session, doc!.Id, rev);
    }

    private static List<string> CollectNodeIdsByType(UiNode root, string widgetType)
    {
        var ids = new List<string>();
        void Walk(UiNode n)
        {
            if (string.Equals(n.Type, widgetType, StringComparison.Ordinal)) ids.Add(n.Id);
            foreach (UiNode c in n.Children) Walk(c);
            foreach (var list in n.Slots.Values) foreach (UiNode c in list) Walk(c);
        }
        Walk(root);
        return ids;
    }

    private static UiBenchmarkTaskGroupReport BuildGroupReport(
        string taskGroup,
        string sourceDoc,
        string inputDigest,
        List<UiBenchmarkSampleRecord> samples,
        UiAssetProtectionCounters protection,
        double? costPer1kTokensUsd)
    {
        var applicable = samples.Where(static s => s.Applicable).ToList();
        var manualSamples = applicable.Where(static s => string.Equals(s.ActorGroup, "Manual", StringComparison.Ordinal) || s.WorkflowMode == "ManualOnly").ToList();
        var aiSamples = applicable.Where(static s => !string.Equals(s.ActorGroup, "Manual", StringComparison.Ordinal) && s.WorkflowMode != "ManualOnly").ToList();

        double median = ComputeMedian(applicable.Select(static s => s.ElapsedMs));
        double manualMedian = ComputeMedian(manualSamples.Select(static s => s.ElapsedMs));
        double aiMedian = ComputeMedian(aiSamples.Select(static s => s.ElapsedMs));

        int failCount = applicable.Count(static s => !s.Succeeded);
        int aiFirst = aiSamples.Count(static s => s.FirstPassSuccess && s.Succeeded);
        int aiFinal = aiSamples.Count(static s => s.Succeeded);
        double firstRate = aiSamples.Count > 0 ? (double)aiFirst / aiSamples.Count : 1.0;
        double finalRate = aiSamples.Count > 0 ? (double)aiFinal / aiSamples.Count : 1.0;

        int inBytes = aiSamples.Sum(static s => s.InputBytes);
        int outBytes = aiSamples.Sum(static s => s.OutputBytes);
        int estTokens = (int)Math.Ceiling((inBytes + outBytes) / 4.0);
        string costPerSuccess = ComputeCostPerSuccessfulTask(estTokens, aiFinal, costPer1kTokensUsd);
        string costStatus = string.Equals(costPerSuccess, "uncomputable", StringComparison.Ordinal) ? "uncomputable" : "computed";

        return new UiBenchmarkTaskGroupReport(
            taskGroup,
            sourceDoc,
            inputDigest,
            applicable.Count,
            failCount,
            median,
            applicable.Sum(static s => s.OperationCount),
            applicable.Sum(static s => s.UndoCount),
            firstRate,
            finalRate,
            applicable.Sum(static s => s.RepairRounds),
            applicable.Sum(static s => s.HumanInterventions),
            aiSamples.Sum(static s => s.ToolCallCount),
            inBytes,
            outBytes,
            estTokens,
            applicable.Sum(static s => s.ElapsedMs),
            costPerSuccess,
            protection,
            samples,
            ManualSampleCount: manualSamples.Count,
            AiSampleCount: aiSamples.Count,
            ManualMedianElapsedMs: manualMedian,
            AiMedianElapsedMs: aiMedian,
            CostStatus: costStatus);
    }

    public static string ComputeCostPerSuccessfulTask(int estimatedTokens, int successCount, double? costPer1kTokensUsd = null) =>
        successCount <= 0 || !costPer1kTokensUsd.HasValue || costPer1kTokensUsd.Value <= 0.0
            ? "uncomputable"
            : string.Create(CultureInfo.InvariantCulture, $"${(estimatedTokens / 1000.0 * costPer1kTokensUsd.Value / successCount):F6}");

    private static double ComputeMedian(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(static v => v).ToList();
        return sorted.Count == 0 ? 0.0 : sorted[sorted.Count / 2];
    }

    private static int MeasureReceiptBytes(UiCommitReceipt receipt)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) UiAuthoringProtocol.WriteReceipt(w, receipt);
        return (int)ms.Length;
    }

    private static int MeasureAutoRepairBytes(UiAutoRepairResult res)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) UiAuthoringProtocol.WriteAutoRepairResult(w, res);
        return (int)ms.Length;
    }

    private static string ComputeSha256(string text) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static void WriteProtection(Utf8JsonWriter w, string propName, UiAssetProtectionCounters p)
    {
        w.WritePropertyName(propName);
        w.WriteStartObject();
        w.WriteNumber("unauthorizedWrites", p.UnauthorizedWrites);
        w.WriteNumber("silentDraftLoss", p.SilentDraftLoss);
        w.WriteNumber("lockedRegionMutations", p.LockedRegionMutations);
        w.WriteNumber("erroneousActions", p.ErroneousActions);
        w.WriteNumber("postUndoInconsistencies", p.PostUndoInconsistencies);
        w.WriteNumber("duplicateCommits", p.DuplicateCommits);
        w.WriteNumber("totalViolations", p.TotalViolations);
        w.WriteEndObject();
    }
}

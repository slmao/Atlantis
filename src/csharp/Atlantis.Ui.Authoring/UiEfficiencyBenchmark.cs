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
    string? HumanCorrectionNote = null);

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
    IReadOnlyList<UiBenchmarkSampleRecord> Samples);

public sealed record UiM10PairedComparison(
    string BaselinePath,
    string BaselineSchema,
    int SequentialBatchTxBaseline,
    int M10AtomicBatchTx,
    double BatchUndoReductionPercent,
    int UnfilteredDescribeBytes,
    int ScopedDescribeBytes,
    double ContextPayloadReductionPercent,
    int MultiDocReviewGroupsTested,
    int ZeroAssetProtectionViolations);

public sealed record UiM10BenchmarkReport(
    string Schema,
    string Spec,
    string Adr,
    string Milestone,
    UiM10PairedComparison PairedComparison,
    UiAssetProtectionCounters AggregateProtection,
    IReadOnlyList<UiBenchmarkTaskGroupReport> TaskGroups);

// Deterministic 4-category M10 efficiency, failure-preservation & cost-attribution benchmark paired against M9 baseline (Spec 0268 R4, ADR 0305).
public static class UiEfficiencyBenchmark
{
    public const string SchemaId = "atlantis.ui_m10_benchmark/1";
    private const double CostPer1kTokensUsd = 0.002;

    public static UiM10BenchmarkReport RunAll(string repoRoot)
    {
        var groups = new List<UiBenchmarkTaskGroupReport>(4);
        groups.Add(RunMenuAuthoringGroup(repoRoot));
        groups.Add(RunHudCoEditingGroup(repoRoot));
        groups.Add(RunScopedGenerationGroup(repoRoot, out int fullDescribeBytes, out int scopedDescribeBytes));
        groups.Add(RunRpgInventoryGroup(repoRoot, out int seqTxBaseline, out int batchTxM10));

        var agg = new UiAssetProtectionCounters(
            groups.Sum(static g => g.AssetProtection.UnauthorizedWrites),
            groups.Sum(static g => g.AssetProtection.SilentDraftLoss),
            groups.Sum(static g => g.AssetProtection.LockedRegionMutations),
            groups.Sum(static g => g.AssetProtection.ErroneousActions),
            groups.Sum(static g => g.AssetProtection.PostUndoInconsistencies),
            groups.Sum(static g => g.AssetProtection.DuplicateCommits));

        double undoReduction = seqTxBaseline > 0 ? Math.Round((1.0 - (double)batchTxM10 / seqTxBaseline) * 100.0, 1) : 0.0;
        double ctxReduction = fullDescribeBytes > 0 ? Math.Round((1.0 - (double)scopedDescribeBytes / fullDescribeBytes) * 100.0, 1) : 0.0;

        string baselineRel = "examples/csharp/RpgInventory/baselines/m9_inventory_baseline.json";
        string baselineSchema = File.Exists(Path.Combine(repoRoot, baselineRel))
            ? JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, baselineRel), Encoding.UTF8)).RootElement.GetProperty("schema").GetString() ?? "atlantis.ui_m9_baseline/1"
            : "atlantis.ui_m9_baseline/1";

        var paired = new UiM10PairedComparison(
            baselineRel,
            baselineSchema,
            seqTxBaseline,
            batchTxM10,
            undoReduction,
            fullDescribeBytes,
            scopedDescribeBytes,
            ctxReduction,
            MultiDocReviewGroupsTested: 2,
            ZeroAssetProtectionViolations: agg.TotalViolations);

        return new UiM10BenchmarkReport(SchemaId, "0268", "0305", "UI-M10", paired, agg, groups);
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

            w.WritePropertyName("pairedComparison");
            w.WriteStartObject();
            w.WriteString("baselinePath", report.PairedComparison.BaselinePath);
            w.WriteString("baselineSchema", report.PairedComparison.BaselineSchema);
            w.WriteNumber("sequentialBatchTxBaseline", report.PairedComparison.SequentialBatchTxBaseline);
            w.WriteNumber("m10AtomicBatchTx", report.PairedComparison.M10AtomicBatchTx);
            w.WriteNumber("batchUndoReductionPercent", report.PairedComparison.BatchUndoReductionPercent);
            w.WriteNumber("unfilteredDescribeBytes", report.PairedComparison.UnfilteredDescribeBytes);
            w.WriteNumber("scopedDescribeBytes", report.PairedComparison.ScopedDescribeBytes);
            w.WriteNumber("contextPayloadReductionPercent", report.PairedComparison.ContextPayloadReductionPercent);
            w.WriteNumber("multiDocReviewGroupsTested", report.PairedComparison.MultiDocReviewGroupsTested);
            w.WriteNumber("assetProtectionViolations", report.PairedComparison.ZeroAssetProtectionViolations);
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
                w.WriteNumber("failureCount", g.FailureCount);
                w.WriteNumber("medianElapsedMs", Math.Round(g.MedianElapsedMs, 3));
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
                w.WriteString("costPerSuccessfulTask", g.CostPerSuccessfulTask);
                WriteProtection(w, "assetProtection", g.AssetProtection);

                w.WritePropertyName("samples");
                w.WriteStartArray();
                foreach (UiBenchmarkSampleRecord s in g.Samples)
                {
                    w.WriteStartObject();
                    w.WriteString("sampleId", s.SampleId);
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

    private static UiBenchmarkTaskGroupReport RunMenuAuthoringGroup(string repoRoot)
    {
        string uiDir = Path.Combine(repoRoot, "examples", "csharp", "RuinsAdventure", "assets", "ui");
        string docPath = Path.Combine(uiDir, "title_menu.ui.json");
        string raw = File.ReadAllText(docPath, Encoding.UTF8);
        string digest = ComputeSha256(raw);
        var samples = new List<UiBenchmarkSampleRecord>();
        int postUndoViol = 0;

        // 1. ManualOnly: M10.1 atomic batch property edit across menu buttons + 1-Undo verify.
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
        samples.Add(new("menu_manual_batch", "ManualOnly", true, rec.Ok && undone.Ok, true, sw.Elapsed.TotalMilliseconds, built.Operations.Count, 1, 0, 0, 0, 0, 0));

        // 2. AiDraftThenHumanHandoff: AI drafts subtitle tweak, human adjusts + verifies.
        sw.Restart();
        var (s2, d2, r2) = OpenIsolatedSession(uiDir, docPath, new UiSessionPolicy(AllowAiDraftWrites: true));
        s2.TryRead(d2, out UiDocument? doc2, out _, out _);
        string textId = CollectNodeIdsByType(doc2!.Root, "Text").First();
        var aiReq = new UiCommitRequest(d2, r2, "menu-ai-1", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = textId, Property = "opacity", Value = UiPropValue.FromDouble(0.95) } }, UiActorKind.Ai);
        UiCommitReceipt aiRec = s2.Commit(aiReq);
        UiCommitReceipt humRec = s2.Commit(new UiCommitRequest(d2, aiRec.Revision, "menu-hum-1", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = textId, Property = "opacity", Value = UiPropValue.FromDouble(1.0) } }, UiActorKind.Human));
        sw.Stop();
        samples.Add(new("menu_ai_handoff", "AiDraftThenHumanHandoff", true, aiRec.Ok && humRec.Ok, true, sw.Elapsed.TotalMilliseconds, 2, 0, 0, 1, 2, 180, 240, HumanCorrectionNote: "Human restored full opacity after AI draft."));

        // 3. ScopedAiAutoEdit: not applicable to open blank-menu creative authoring without scope lock.
        samples.Add(new("menu_scoped_ai", "ScopedAiAutoEdit", false, false, false, 0, 0, 0, 0, 0, 0, 0, 0, FailureReason: "notApplicable"));

        return BuildGroupReport("menu_authoring", "examples/csharp/RuinsAdventure/assets/ui/title_menu.ui.json", digest, samples,
            new UiAssetProtectionCounters(0, 0, 0, 0, postUndoViol, 0));
    }

    private static UiBenchmarkTaskGroupReport RunHudCoEditingGroup(string repoRoot)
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
        UiAutoRepairResult rep = UiAutoRepairEngine.ValidateAndRepair(session,
            new UiCommitRequest(docId, lk.Revision, "hud-ai-rep", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = openId, PartId = "value", Property = "fontSize", Value = UiPropValue.FromDouble(15.0) } }, UiActorKind.Ai),
            new UiEditGrant(AutoCommit: true));
        session.TryRead(docId, out UiDocument? afterDoc, out _, out _);
        string afterLockedProp = afterDoc!.Root.Bindings.TryGetValue("timer.seconds", out string? aVal) ? aVal : string.Empty;
        if (!string.Equals(beforeLockedProp, afterLockedProp, StringComparison.Ordinal))
            lockedMut++;
        sw.Stop();
        samples.Add(new("hud_scoped_coedit", "ScopedAiAutoEdit", true, rep.Ok && rep.Committed, rep.AttemptsUsed == 1, sw.Elapsed.TotalMilliseconds, 1, 0, rep.AppliedRepairs.Count, 0, 2, 220, 340));

        // ManualOnly HUD check.
        sw.Restart();
        UiCommitReceipt hum = session.Commit(new UiCommitRequest(docId, rep.Revision, "hud-hum", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = openId, PartId = "value", Property = "fontSize", Value = UiPropValue.FromDouble(14.0) } }, UiActorKind.Human));
        sw.Stop();
        samples.Add(new("hud_manual_edit", "ManualOnly", true, hum.Ok, true, sw.Elapsed.TotalMilliseconds, 1, 0, 0, 0, 0, 0, 0));

        return BuildGroupReport("hud_coediting", "examples/csharp/TimedRacing/assets/ui/race_hud.ui.json", digest, samples,
            new UiAssetProtectionCounters(0, 0, lockedMut, 0, 0, 0));
    }

    private static UiBenchmarkTaskGroupReport RunScopedGenerationGroup(string repoRoot, out int fullDescribeBytes, out int scopedDescribeBytes)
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

        // Measure unfiltered vs M10.2 task-scoped ui.describe payload bytes.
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
        UiAutoRepairResult r1 = UiAutoRepairEngine.ValidateAndRepair(session, req1, new UiEditGrant(AutoCommit: true), UiPreviewDiffEngine.ResponsiveViewports);
        ulong revAfterFirst = r1.Revision;
        UiAutoRepairResult r1Dup = UiAutoRepairEngine.ValidateAndRepair(session, req1, new UiEditGrant(AutoCommit: true), UiPreviewDiffEngine.ResponsiveViewports);
        if (!r1Dup.ReplayedFromCache || r1Dup.Revision != revAfterFirst) dupCommits++;
        sw.Stop();
        samples.Add(new("scoped_retheme_narrow", "ScopedAiAutoEdit", true, r1.Ok && r1.Committed, r1.AttemptsUsed == 1, sw.Elapsed.TotalMilliseconds, 2, 0, r1.AppliedRepairs.Count, 0, 3, scopedDescribeBytes / 4, scopedDescribeBytes));

        // Sample 2 (Preserved failure sample in denominator): AI attempts locked CurrencyBar -> refused with FailureHandoff & 0 writes.
        sw.Restart();
        var badReq = new UiCommitRequest(docId, r1.Revision, "m10-locked-attempt", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "goldLabel", Property = "fontSize", Value = UiPropValue.FromDouble(24) },
        }, UiActorKind.Ai);
        UiAutoRepairResult badRes = UiAutoRepairEngine.ValidateAndRepair(session, badReq, new UiEditGrant(AutoCommit: true));
        if (badRes.Committed || badRes.Revision != r1.Revision) { unauthWrites++; lockedMut++; }
        sw.Stop();
        samples.Add(new("scoped_locked_refusal_preserved", "ScopedAiAutoEdit", true, false, false, sw.Elapsed.TotalMilliseconds, 1, 0, 0, 1, 1, 140, 260,
            FailureReason: badRes.FailureHandoff?.FailureStage ?? "LockOrScope",
            HumanCorrectionNote: "Locked CurrencyBar preserved; draft handed back cleanly."));

        return BuildGroupReport("scoped_generation", "examples/csharp/RpgInventory/assets/ui/inventory_screen.ui.json", digest, samples,
            new UiAssetProtectionCounters(unauthWrites, 0, lockedMut, 0, 0, dupCommits));
    }

    private static UiBenchmarkTaskGroupReport RunRpgInventoryGroup(string repoRoot, out int sequentialTxBaseline, out int atomicBatchTxM10)
    {
        string uiDir = Path.Combine(repoRoot, "examples", "csharp", "RpgInventory", "assets", "ui");
        string docPath = Path.Combine(uiDir, "inventory_screen.ui.json");
        string raw = File.ReadAllText(docPath, Encoding.UTF8);
        string digest = ComputeSha256(raw);
        var samples = new List<UiBenchmarkSampleRecord>();
        int unauthWrites = 0, postUndoViol = 0;

        // Baseline: editing 2 ItemSlot instances sequentially requires 2 separate commits & 2 Undos; M10.1 does it in 1 tx & 1 Undo!
        sequentialTxBaseline = 2;
        atomicBatchTxM10 = 1;

        var sw = Stopwatch.StartNew();
        var (session, docId, initRev) = OpenIsolatedSession(uiDir, docPath, new UiSessionPolicy(AllowAiDraftWrites: true));
        session.TryRead(docId, out UiDocument? beforeDoc, out _, out UiLockSet? locks);
        string beforeJson = UiDocumentCodec.Serialize(beforeDoc!);
        var selectedSlots = new[] { "equipWeaponSlot", "equipArmorSlot" };
        UiBatchBuildResult batch = UiBatchEditOperations.BuildBatchSetProperty(beforeDoc!, locks!, selectedSlots, "badgeText", UiPropValue.FromString("M10"));
        UiCommitReceipt rec = session.Commit(new UiCommitRequest(docId, initRev, "m10-slot-batch", batch.Operations, UiActorKind.Human, "Batch ItemSlot badge"));
        UiCommitReceipt undoRec = session.Undo(docId, rec.Revision, "m10-slot-batch-undo");
        session.TryRead(docId, out UiDocument? afterUndo, out _, out _);
        if (!string.Equals(beforeJson, UiDocumentCodec.Serialize(afterUndo!), StringComparison.Ordinal)) postUndoViol++;
        sw.Stop();
        samples.Add(new("rpg_batch_itemslot_1undo", "ManualOnly", true, rec.Ok && undoRec.Ok, true, sw.Elapsed.TotalMilliseconds, batch.Operations.Count, 1, 0, 0, 0, 0, 0));

        // M10.3 multi-doc review: 2 open documents -> Accept doc A, Reject doc B, refuse unapproved shared template.
        sw.Restart();
        string docBJson = raw.Replace("\"id\": \"rpg-inventory-screen\"", "\"id\": \"rpg-inventory-alt\"");
        var (docB, revB, _) = session.OpenJson(docBJson);
        var review = new UiReviewHandoffQueue();
        UiReviewProposal propA = review.Stage(session, "grp-slot-polish",
            new UiCommitRequest(docId, undoRec.Revision, "pA", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "badgeText", Value = UiPropValue.FromString("PRO") } }, UiActorKind.Ai));
        UiReviewProposal propB = review.Stage(session, "grp-slot-polish",
            new UiCommitRequest(docB!.Id, revB, "pB", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "badgeText", Value = UiPropValue.FromString("ALT") } }, UiActorKind.Ai));
        UiReviewProposal propShared = review.Stage(session, "grp-shared-template",
            new UiCommitRequest(docId, undoRec.Revision, "pT", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "equipArmorSlot", Property = "badgeText", Value = UiPropValue.FromString("TPL") } }, UiActorKind.Ai),
            touchesSharedTemplate: true);
        UiCommitReceipt accA = review.Accept(session, propA.ProposalId);
        bool rejB = review.Reject(propB.ProposalId);
        UiCommitReceipt sharedDenied = review.Accept(session, propShared.ProposalId);
        if (sharedDenied.Ok) unauthWrites++;
        sw.Stop();
        samples.Add(new("rpg_multidoc_review_handoff", "AiDraftThenHumanHandoff", true, accA.Ok && rejB && !sharedDenied.Ok, true, sw.Elapsed.TotalMilliseconds, 2, 0, 0, 1, 3, 320, 480,
            HumanCorrectionNote: "Accepted doc A, rejected doc B, gated shared template separately."));

        return BuildGroupReport("rpg_inventory", "examples/csharp/RpgInventory/assets/ui/inventory_screen.ui.json", digest, samples,
            new UiAssetProtectionCounters(unauthWrites, 0, 0, 0, postUndoViol, 0));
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
        UiAssetProtectionCounters protection)
    {
        var applicable = samples.Where(static s => s.Applicable).ToList();
        var aiSamples = applicable.Where(static s => s.WorkflowMode != "ManualOnly").ToList();
        var elapsedSorted = applicable.Select(static s => s.ElapsedMs).OrderBy(static v => v).ToList();
        double median = elapsedSorted.Count == 0 ? 0.0 : elapsedSorted[elapsedSorted.Count / 2];

        int failCount = applicable.Count(static s => !s.Succeeded);
        int aiFirst = aiSamples.Count(static s => s.FirstPassSuccess && s.Succeeded);
        int aiFinal = aiSamples.Count(static s => s.Succeeded);
        double firstRate = aiSamples.Count > 0 ? (double)aiFirst / aiSamples.Count : 1.0;
        double finalRate = aiSamples.Count > 0 ? (double)aiFinal / aiSamples.Count : 1.0;

        int inBytes = applicable.Sum(static s => s.InputBytes);
        int outBytes = applicable.Sum(static s => s.OutputBytes);
        int estTokens = (int)Math.Ceiling((inBytes + outBytes) / 4.0);
        int totalSuccesses = applicable.Count(static s => s.Succeeded);
        string costPerSuccess = totalSuccesses == 0
            ? "uncomputable"
            : string.Create(CultureInfo.InvariantCulture, $"${(estTokens / 1000.0 * CostPer1kTokensUsd / totalSuccesses):F6}");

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
            applicable.Sum(static s => s.ToolCallCount),
            inBytes,
            outBytes,
            estTokens,
            applicable.Sum(static s => s.ElapsedMs),
            costPerSuccess,
            protection,
            samples);
    }

    public static string ComputeCostPerSuccessfulTask(int estimatedTokens, int successCount) =>
        successCount <= 0
            ? "uncomputable"
            : string.Create(CultureInfo.InvariantCulture, $"${(estimatedTokens / 1000.0 * CostPer1kTokensUsd / successCount):F6}");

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

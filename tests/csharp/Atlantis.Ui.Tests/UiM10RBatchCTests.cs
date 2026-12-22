using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;

namespace Atlantis.Ui.Tests;

// Spec 0275 / ADR 0312 (UI M10-R Batch C): P1-08 part describe, P1-09 preview-to-review staging, P1-10 benchmark baseline integrity.
internal static class UiM10RBatchCTests
{
    public static void Run(string fixturesDir)
    {
        string repoRoot = Path.GetFullPath(Path.Combine(fixturesDir, "..", "..", "..", ".."));
        string rpgUiDir = Path.Combine(repoRoot, "examples", "csharp", "RpgInventory", "assets", "ui");
        Assert(Directory.Exists(rpgUiDir), $"Batch C: missing RpgInventory UI dir {rpgUiDir}");

        TestP108ComponentPartDescribeAndNonElevation(rpgUiDir);
        TestP109PreviewDiffStageForReviewAndQueueSync(rpgUiDir);
        TestP110BenchmarkBaselineIntegrityAndMeasuredReplays(repoRoot);
        Console.WriteLine("PASS: ui-m10r-batch-c");
    }

    private static void TestP108ComponentPartDescribeAndNonElevation(string rpgUiDir)
    {
        var (cat, _) = UiProjectCatalog.LoadFromDirectory(rpgUiDir);
        var partOnlyScope = new UiEditScope(AllowedNodeIds: new HashSet<string>(StringComparer.Ordinal) { "equipWeaponSlot/title" });
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AiScopeCeiling: partOnlyScope));
        session.AttachProjectCatalog(cat!);
        var (doc, rev, _) = session.OpenJson(File.ReadAllText(Path.Combine(rpgUiDir, "inventory_screen.ui.json"), Encoding.UTF8));
        Assert(doc is not null, "P1-08: opened inventory_screen.ui.json");

        using var server = new UiAuthoringServer(session, projectRoot: rpgUiDir)
        {
            EditorContextProvider = () => (doc!.Id, "equipWeaponSlot/title"),
        };
        using var client = new UiAuthoringClient(server.Discovery);

        // Implicit active selection (focusNodes omitted) vs explicit focusNodes=["equipWeaponSlot/title"] must produce identical part context.
        string implicitRaw = client.CallRaw("ui.describe", w =>
        {
            w.WriteString("document", doc!.Id);
            w.WriteString("taskGoal", "responsive");
        });
        string explicitRaw = client.CallRaw("ui.describe", w =>
        {
            w.WriteString("document", doc!.Id);
            w.WriteString("taskGoal", "responsive");
            w.WritePropertyName("focusNodes");
            w.WriteStartArray();
            w.WriteStringValue("equipWeaponSlot/title");
            w.WriteEndArray();
        });
        Assert(string.Equals(implicitRaw, explicitRaw, StringComparison.Ordinal),
            "P1-08: implicit active part selection and explicit focusNodes must emit identical scoped describe payloads.");

        using (JsonDocument parsed = JsonDocument.Parse(explicitRaw))
        {
            JsonElement root = parsed.RootElement;
            Assert(root.GetProperty("ok").GetBoolean(), "P1-08: valid part focus must return ok=true.");
            JsonElement tc = root.GetProperty("taskContext");
            JsonElement nodes = tc.GetProperty("nodes");
            Assert(nodes.GetArrayLength() == 1, $"P1-08: expected 1 resolved part node (got {nodes.GetArrayLength()}).");
            JsonElement partNode = nodes[0];
            Assert(partNode.GetProperty("id").GetString() == "equipWeaponSlot/title" &&
                   partNode.GetProperty("isComponentPart").GetBoolean() &&
                   partNode.GetProperty("parentInstanceId").GetString() == "equipWeaponSlot" &&
                   partNode.GetProperty("partId").GetString() == "title" &&
                   partNode.GetProperty("component").GetString() == "ItemSlot@1.0.0" &&
                   !string.IsNullOrWhiteSpace(partNode.GetProperty("componentVersion").GetString()) &&
                   !string.IsNullOrWhiteSpace(partNode.GetProperty("digest").GetString()) &&
                   partNode.GetProperty("overridableProps").GetArrayLength() > 0 &&
                   partNode.GetProperty("allowedByCeiling").GetBoolean() &&
                   !partNode.GetProperty("parentAllowedByCeiling").GetBoolean() &&
                   partNode.GetProperty("aiWriteAuthorized").GetBoolean(),
                "P1-08: part describe must include parent instance, component version/digest, overridable props, and non-elevated auth.");

            Assert(tc.GetProperty("components").TryGetProperty("ItemSlot@1.0.0", out _),
                "P1-08: taskContext.components must include ItemSlot@1.0.0 metadata.");

            JsonElement layout = tc.GetProperty("layout");
            Assert(layout.GetArrayLength() == 4, "P1-08: responsive describe must probe all 4 viewports.");
            foreach (JsonElement vp in layout.EnumerateArray())
            {
                bool hasPartRect = vp.GetProperty("nodes").EnumerateArray().Any(n =>
                    n.GetProperty("id").GetString() == "equipWeaponSlot/title" &&
                    n.GetProperty("rect")[2].GetDouble() > 0 &&
                    n.GetProperty("rect")[3].GetDouble() > 0);
                Assert(hasPartRect, $"P1-08: viewport '{vp.GetProperty("viewport").GetString()}' must emit non-empty layout rect for equipWeaponSlot/title.");
            }
        }

        // Verify part-only scope NEVER elevates write access to parent instance or sibling part!
        string siblingRaw = client.CallRaw("ui.describe", w =>
        {
            w.WriteString("document", doc!.Id);
            w.WritePropertyName("focusNodes");
            w.WriteStartArray();
            w.WriteStringValue("equipWeaponSlot/badge");
            w.WriteEndArray();
        });
        using (JsonDocument sdoc = JsonDocument.Parse(siblingRaw))
        {
            JsonElement sib = sdoc.RootElement.GetProperty("taskContext").GetProperty("nodes")[0];
            Assert(!sib.GetProperty("allowedByCeiling").GetBoolean() && !sib.GetProperty("aiWriteAuthorized").GetBoolean(),
                "P1-08: sibling part equipWeaponSlot/badge must remain unauthorized when ceiling is equipWeaponSlot/title.");
        }
        UiCommitReceipt parentDeny = session.Commit(new UiCommitRequest(doc!.Id, rev, "p108-parent-deny", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "badgeText", Value = UiPropValue.FromString("NO") },
        }, UiActorKind.Ai));
        Assert(!parentDeny.Ok && parentDeny.Diagnostics.Any(static d => d.Code == UiErrorCode.ScopeViolation),
            "P1-08: part scope must not grant write access to parent component instance.");

        // Invalid explicit focusNodes must NOT silently return ok=true with empty nodes[].
        string missingRaw = client.CallRaw("ui.describe", w =>
        {
            w.WriteString("document", doc.Id);
            w.WritePropertyName("focusNodes");
            w.WriteStartArray();
            w.WriteStringValue("equipWeaponSlot/missingPart");
            w.WriteEndArray();
        });
        using (JsonDocument mdoc = JsonDocument.Parse(missingRaw))
        {
            JsonElement mr = mdoc.RootElement;
            Assert(!mr.GetProperty("ok").GetBoolean(), "P1-08: invalid explicit focusNodes must return ok=false.");
            bool hasNotFound = mr.GetProperty("diagnostics").EnumerateArray().Any(d => d.GetProperty("code").GetString() == "NodeNotFound");
            Assert(hasNotFound && mr.GetProperty("taskContext").GetProperty("missingFocusNodes").GetArrayLength() == 1,
                "P1-08: invalid explicit focusNodes must emit NodeNotFound diagnostic and missingFocusNodes.");
        }
    }

    private static void TestP109PreviewDiffStageForReviewAndQueueSync(string rpgUiDir)
    {
        var (cat, _) = UiProjectCatalog.LoadFromDirectory(rpgUiDir);
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: false, AllowSharedTemplateWrites: false));
        session.AttachProjectCatalog(cat!);
        var (doc, rev, _) = session.OpenJson(File.ReadAllText(Path.Combine(rpgUiDir, "inventory_screen.ui.json"), Encoding.UTF8));

        var sharedQueue = new UiReviewHandoffQueue();
        int stagedEvents = 0;
        using var server = new UiAuthoringServer(session, projectRoot: rpgUiDir, reviewQueue: sharedQueue);
        server.ReviewProposalStaged += _ => stagedEvents++;
        using var client = new UiAuthoringClient(server.Discovery);

        // Plain ui.previewDiff (stageForReview omitted) writes 0 revisions and stages 0 proposals.
        string plainRaw = client.CallRaw("ui.previewDiff", w =>
        {
            w.WriteString("document", doc!.Id);
            w.WriteNumber("expectedRevision", rev);
            w.WriteString("actor", "Ai");
            w.WritePropertyName("operations");
            UiAuthoringProtocol.WriteOperations(w, new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "badgeText", Value = UiPropValue.FromString("PVW") },
            });
        });
        using (JsonDocument pDoc = JsonDocument.Parse(plainRaw))
        {
            Assert(pDoc.RootElement.GetProperty("ok").GetBoolean() && !pDoc.RootElement.TryGetProperty("stagedProposal", out _),
                "P1-09: plain previewDiff must succeed without staging a proposal.");
        }
        session.TryRead(doc!.Id, out _, out ulong revAfterPlain, out _);
        Assert(revAfterPlain == rev && sharedQueue.Proposals.Count == 0 && stagedEvents == 0,
            "P1-09: plain previewDiff must leave revision unchanged and review queue empty.");

        // Opt-in stageForReview=true writes 0 revisions, stages proposal with digest/deltas, and fires ReviewProposalStaged!
        string stageRaw = client.CallRaw("ui.previewDiff", w =>
        {
            w.WriteString("document", doc.Id);
            w.WriteNumber("expectedRevision", rev);
            w.WriteString("actor", "Ai");
            w.WriteBoolean("stageForReview", true);
            w.WriteString("groupId", "grp-loopback");
            w.WriteString("summary", "Badge polish via preview");
            w.WritePropertyName("operations");
            UiAuthoringProtocol.WriteOperations(w, new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "badgeText", Value = UiPropValue.FromString("REV") },
            });
        });
        string stagedId;
        using (JsonDocument sDoc = JsonDocument.Parse(stageRaw))
        {
            JsonElement sr = sDoc.RootElement;
            Assert(sr.GetProperty("ok").GetBoolean(), "P1-09: stageForReview previewDiff must return ok=true.");
            JsonElement sp = sr.GetProperty("stagedProposal");
            stagedId = sp.GetProperty("proposalId").GetString()!;
            Assert(sp.GetProperty("groupId").GetString() == "grp-loopback" &&
                   sp.GetProperty("status").GetString() == "Pending" &&
                   sp.GetProperty("baseRevision").GetUInt64() == rev &&
                   sp.GetProperty("baseDocumentDigest").GetString()!.StartsWith("sha256:", StringComparison.Ordinal) &&
                   sp.GetProperty("viewportDeltas").GetArrayLength() == 4,
                "P1-09: stagedProposal payload must carry proposalId, baseRevision, digest, Pending status, and 4 viewport deltas.");
        }
        session.TryRead(doc.Id, out _, out ulong revAfterStage, out _);
        Assert(revAfterStage == rev && sharedQueue.Proposals.Count == 1 && stagedEvents == 1,
            "P1-09: stageForReview must write 0 revisions and immediately notify ReviewProposalStaged.");

        // Human review accept works even in default Preview-Only mode while still preserving revision & locks.
        UiCommitReceipt accepted = sharedQueue.Accept(session, stagedId, humanApproved: true);
        Assert(accepted.Ok && accepted.Revision == rev + 1, "P1-09: human-approved accept commits staged AI preview cleanly.");
        UiCommitReceipt undone = sharedQueue.UndoAccepted(session, stagedId);
        Assert(undone.Ok && sharedQueue.Find(stagedId)!.Status == UiReviewStatus.Undone, "P1-09: UndoAccepted succeeds cleanly.");

        // Shared-template staged proposal via loopback must remain Conflict until AllowSharedTemplateWrites=true.
        string tplRaw = client.CallRaw("ui.previewDiff", w =>
        {
            w.WriteString("document", doc.Id);
            w.WriteNumber("expectedRevision", undone.Revision);
            w.WriteString("actor", "Ai");
            w.WriteBoolean("stageForReview", true);
            w.WriteBoolean("touchesSharedTemplate", true);
            w.WriteString("groupId", "grp-tpl");
            w.WritePropertyName("operations");
            UiAuthoringProtocol.WriteOperations(w, new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = "equipArmorSlot", Property = "badgeText", Value = UiPropValue.FromString("TPL") },
            });
        });
        string tplId;
        using (JsonDocument tDoc = JsonDocument.Parse(tplRaw))
        {
            JsonElement tr = tDoc.RootElement;
            tplId = tr.GetProperty("stagedProposal").GetProperty("proposalId").GetString()!;
            Assert(!tr.GetProperty("ok").GetBoolean() && tr.GetProperty("stagedProposal").GetProperty("status").GetString() == "Conflict",
                "P1-09: shared-template staging without AllowSharedTemplateWrites must flag Conflict.");
        }
        Assert(!sharedQueue.Accept(session, tplId, humanApproved: true).Ok, "P1-09: unapproved shared-template accept must fail.");
        session.Policy = session.Policy with { AllowSharedTemplateWrites = true };
        Assert(sharedQueue.Accept(session, tplId, humanApproved: true).Ok, "P1-09: explicit AllowSharedTemplateWrites enables accept.");
    }

    private static void TestP110BenchmarkBaselineIntegrityAndMeasuredReplays(string repoRoot)
    {
        // 1. Valid baseline: comparable=true, real measured sequential vs batch replay receipts, separated Manual vs AI metrics.
        UiM10BenchmarkReport valid = UiEfficiencyBenchmark.RunAll(repoRoot);
        Assert(valid.PairedComparison.Comparable && valid.PairedComparison.ComparisonStatus == "comparable" &&
               valid.PairedComparison.BaselineComponentDigest == valid.PairedComparison.LiveComponentDigest &&
               !string.IsNullOrWhiteSpace(valid.PairedComparison.LiveComponentDigest),
            $"P1-10: live repo baseline must verify as comparable with matching ItemSlot@1.0.0 digest (reason={valid.PairedComparison.IncomparableReason}).");
        Assert(valid.PairedComparison.SequentialBatchTxBaseline == 2 && valid.PairedComparison.M10AtomicBatchTx == 1 &&
               valid.PairedComparison.SequentialUndoBaseline == 2 && valid.PairedComparison.M10AtomicUndoCount == 1 &&
               valid.PairedComparison.BaselineToolCalls == 4 && valid.PairedComparison.M10ToolCalls == 2 &&
               valid.PairedComparison.BatchUndoReductionPercent == 50.0,
            "P1-10: real measured sequential vs atomic batch replay must derive exact tx/undo/tool counts.");
        Assert(valid.TaskGroups.All(static g => g.CostStatus == "uncomputable" && g.CostPerSuccessfulTask == "uncomputable"),
            "P1-10: unpriced run must report costStatus='uncomputable' instead of fabricated USD.");
        Assert(valid.TaskGroups.Any(static g => g.ManualSampleCount > 0 && g.AiSampleCount > 0),
            "P1-10: task groups must separate Manual and AI sample counts and medians.");
        Assert(UiEfficiencyBenchmark.ComputeCostPerSuccessfulTask(1000, 1, 0.002) == "$0.002000" &&
               UiEfficiencyBenchmark.ComputeCostPerSuccessfulTask(1000, 0, 0.002) == "uncomputable",
            "P1-10: priced cost computes cleanly when successCount > 0 and stays uncomputable at 0.");

        // 2. Missing baseline file -> incomparable, null improvement percentages (zero fabricated claims).
        string missingPath = Path.Combine(Path.GetTempPath(), $"missing_baseline_{Guid.NewGuid():N}.json");
        UiM10BenchmarkReport missing = UiEfficiencyBenchmark.RunAll(repoRoot, baselinePathOverride: missingPath);
        Assert(!missing.PairedComparison.Comparable &&
               missing.PairedComparison.ComparisonStatus == "incomparable" &&
               !string.IsNullOrWhiteSpace(missing.PairedComparison.IncomparableReason) &&
               missing.PairedComparison.BatchUndoReductionPercent is null &&
               missing.PairedComparison.ContextPayloadReductionPercent is null,
            "P1-10: missing baseline must report incomparable with null improvement percentages.");
        string missingJson = UiEfficiencyBenchmark.SerializeJson(missing);
        using (JsonDocument mj = JsonDocument.Parse(missingJson))
        {
            JsonElement pc = mj.RootElement.GetProperty("pairedComparison");
            Assert(!pc.GetProperty("comparable").GetBoolean() &&
                   pc.GetProperty("comparisonStatus").GetString() == "incomparable" &&
                   pc.GetProperty("batchUndoReductionPercent").ValueKind == JsonValueKind.Null &&
                   pc.GetProperty("contextPayloadReductionPercent").ValueKind == JsonValueKind.Null,
                "P1-10: serialized missing-baseline JSON must emit null improvement fields.");
        }

        // 3. Tampered ItemSlot@1.0.0 digest -> incomparable, null improvement percentages.
        string tamperedPath = Path.Combine(Path.GetTempPath(), $"tampered_baseline_{Guid.NewGuid():N}.json");
        try
        {
            string realBaseline = File.ReadAllText(Path.Combine(repoRoot, "examples", "csharp", "RpgInventory", "baselines", "m9_inventory_baseline.json"), Encoding.UTF8);
            string tampered = realBaseline.Replace(valid.PairedComparison.LiveComponentDigest!, "sha256:0000000000000000000000000000000000000000000000000000000000000000");
            File.WriteAllText(tamperedPath, tampered, new UTF8Encoding(false));
            UiM10BenchmarkReport badDigest = UiEfficiencyBenchmark.RunAll(repoRoot, baselinePathOverride: tamperedPath);
            Assert(!badDigest.PairedComparison.Comparable &&
                   badDigest.PairedComparison.ComparisonStatus == "incomparable" &&
                   (badDigest.PairedComparison.IncomparableReason?.Contains("digest mismatch", StringComparison.OrdinalIgnoreCase) ?? false) &&
                   badDigest.PairedComparison.BatchUndoReductionPercent is null &&
                   badDigest.PairedComparison.ContextPayloadReductionPercent is null,
                "P1-10: tampered component digest must report incomparable with null improvement percentages.");
        }
        finally
        {
            try { if (File.Exists(tamperedPath)) File.Delete(tamperedPath); } catch { }
        }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("M10-R Batch C assertion failed: " + msg);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Tests;

// Spec 0268 (UI-M10): Manual batch authoring, task-scoped AI context & repair handoff, per-document review queue, and 4-category cost benchmark.
internal static class UiM10EfficiencyTests
{
    public static void Run(string fixturesDir)
    {
        string repoRoot = Path.GetFullPath(Path.Combine(fixturesDir, "..", "..", "..", ".."));
        string rpgUiDir = Path.Combine(repoRoot, "examples", "csharp", "RpgInventory", "assets", "ui");
        Assert(Directory.Exists(rpgUiDir), $"M9 RpgInventory UI dir not found: {rpgUiDir}");

        TestM101ManualBatchAuthoringAlignDistributeAndSingleUndo(rpgUiDir);
        TestM102ScopedDescribeNarrowRepairFailureHandoffAndDedup(rpgUiDir);
        TestM103MultiDocumentReviewAcceptRejectConcurrentEditAndTemplateGate(rpgUiDir);
        TestM104FourCategoryBenchmarkCostAttributionAndZeroProtectionViolations(repoRoot);
        Console.WriteLine("PASS: ui-m10-efficiency");
    }

    private static void TestM101ManualBatchAuthoringAlignDistributeAndSingleUndo(string rpgUiDir)
    {
        var (cat, _) = UiProjectCatalog.LoadFromDirectory(rpgUiDir);
        var session = new UiAuthoringSession();
        session.AttachProjectCatalog(cat!);
        string raw = File.ReadAllText(Path.Combine(rpgUiDir, "inventory_screen.ui.json"), Encoding.UTF8);
        var (doc, rev, diags) = session.OpenJson(raw);
        Assert(doc is not null && diags.Count == 0, "M10.1: official InventoryScreen opens cleanly.");
        string origJson = UiDocumentCodec.Serialize(doc!);

        // Component find returns all 3 ItemSlot@1.0.0 instances.
        IReadOnlyList<UiComponentInstanceMatch> found = UiBatchEditOperations.FindComponentInstances(doc!, "ItemSlot");
        Assert(found.Count == 3 && found.All(static m => m.Specifier == "ItemSlot@1.0.0"),
            $"M10.1: FindComponentInstances(ItemSlot) expected 3 matches (got {found.Count}).");

        // Batch edit ONLY 2 selected ItemSlot instances (equipWeaponSlot & equipArmorSlot); leave equipAccessorySlot untouched!
        session.TryRead(doc!.Id, out UiDocument? curDoc, out ulong curRev, out UiLockSet? locks);
        var subset = new[] { "equipWeaponSlot", "equipArmorSlot" };
        UiBatchBuildResult batchProp = UiBatchEditOperations.BuildBatchSetProperty(curDoc!, locks!, subset, "badgeText", UiPropValue.FromString("PRO"));
        Assert(batchProp.Ok && batchProp.Operations.Count == 2, "M10.1: batch property builder emitted 2 ops for selected subset.");
        UiCommitReceipt rec = session.Commit(new UiCommitRequest(doc.Id, curRev, "m101-batch-prop", batchProp.Operations, UiActorKind.Human, batchProp.Summary));
        Assert(rec.Ok && rec.Revision == curRev + 1, "M10.1: batch edit commits as 1 atomic revision.");

        session.TryRead(doc.Id, out UiDocument? edited, out _, out _);
        Assert(edited!.Root.FindNode("equipWeaponSlot")!.Props["badgeText"].AsString() == "PRO" &&
               edited.Root.FindNode("equipArmorSlot")!.Props["badgeText"].AsString() == "PRO" &&
               edited.Root.FindNode("equipAccessorySlot")!.Props["badgeText"].AsString() == "EQP",
            "M10.1: batch property edit modified ONLY selected instances and left unselected sibling untouched.");

        // 1 Undo restores exact byte-identical original draft!
        UiCommitReceipt undoRec = session.Undo(doc.Id, rec.Revision, "m101-batch-undo");
        Assert(undoRec.Ok, "M10.1: 1 Undo succeeds.");
        session.TryRead(doc.Id, out UiDocument? restored, out _, out _);
        Assert(string.Equals(origJson, UiDocumentCodec.Serialize(restored!), StringComparison.Ordinal),
            "M10.1: single Undo restored exact original draft.");

        // Align & Distribute on 3 free-positioned Panel children + 1 Undo; refuse layout-controlled Stack children atomically!
        var (alignDoc, aRev) = session.NewDocument("m101-align", new UiCanvas(1280, 720, UiCanvasFit.Contain, false));
        UiCommitReceipt ins = session.Commit(new UiCommitRequest(alignDoc.Id, aRev, "ins3", new[]
        {
            new UiOperation { Op = UiOpKind.Insert, Parent = "root", NodeType = "Button", ExplicitId = "b1", Props = new Dictionary<string, UiPropValue> { ["anchor"] = UiPropValue.FromString("topLeft"), ["inset"] = UiPropValue.FromVec2(40, 20), ["size"] = UiPropValue.FromVec2(100, 36), ["label"] = UiPropValue.FromString("B1") } },
            new UiOperation { Op = UiOpKind.Insert, Parent = "root", NodeType = "Button", ExplicitId = "b2", Props = new Dictionary<string, UiPropValue> { ["anchor"] = UiPropValue.FromString("topLeft"), ["inset"] = UiPropValue.FromVec2(180, 64), ["size"] = UiPropValue.FromVec2(100, 36), ["label"] = UiPropValue.FromString("B2") } },
            new UiOperation { Op = UiOpKind.Insert, Parent = "root", NodeType = "Button", ExplicitId = "b3", Props = new Dictionary<string, UiPropValue> { ["anchor"] = UiPropValue.FromString("topLeft"), ["inset"] = UiPropValue.FromVec2(440, 40), ["size"] = UiPropValue.FromVec2(100, 36), ["label"] = UiPropValue.FromString("B3") } },
        }, UiActorKind.Human));
        Assert(ins.Ok, "M10.1: inserted 3 buttons for align/distribute.");
        session.TryRead(alignDoc.Id, out UiDocument? ad, out ulong curARev, out UiLockSet? aLocks);
        using (var rt = new UiInstance(ad!))
        {
            rt.AttachViewport(1280, 720);
            rt.UpdateLayout();
            UiBatchBuildResult alignTop = UiBatchEditOperations.BuildAlign(ad!, rt, session.Catalog, aLocks!, new[] { "b1", "b2", "b3" }, UiAlignMode.Top);
            Assert(alignTop.Ok && alignTop.Operations.Count == 2, "M10.1: AlignTop moves b2 & b3 to y=20.");
            UiCommitReceipt alignRec = session.Commit(new UiCommitRequest(alignDoc.Id, curARev, "align-top", alignTop.Operations, UiActorKind.Human));
            Assert(alignRec.Ok, "M10.1: AlignTop commits atomically.");
            session.TryRead(alignDoc.Id, out ad, out curARev, out aLocks);
        }
        using (var rt2 = new UiInstance(ad!))
        {
            rt2.AttachViewport(1280, 720);
            rt2.UpdateLayout();
            Assert(MathF.Abs(rt2.FindNode("b2")!.CanvasRect.Y - 20f) < 0.5f && MathF.Abs(rt2.FindNode("b3")!.CanvasRect.Y - 20f) < 0.5f,
                "M10.1: AlignTop aligned all buttons to Y=20.");
            UiBatchBuildResult distH = UiBatchEditOperations.BuildDistribute(ad!, rt2, session.Catalog, aLocks!, new[] { "b1", "b2", "b3" }, UiDistributeAxis.Horizontal);
            Assert(distH.Ok && distH.Operations.Count == 1, "M10.1: DistributeHorizontal centers b2 evenly between b1 and b3.");
            UiCommitReceipt distRec = session.Commit(new UiCommitRequest(alignDoc.Id, curARev, "dist-h", distH.Operations, UiActorKind.Human));
            Assert(distRec.Ok, "M10.1: DistributeHorizontal commits atomically.");
            session.TryRead(alignDoc.Id, out UiDocument? afterDist, out _, out _);
            Assert(Math.Abs(afterDist!.Root.FindNode("b2")!.Props["inset"].AsVec2()[0] - 240.0) < 0.5,
                $"M10.1: b2 X after horizontal distribute expected 240 (got {afterDist.Root.FindNode("b2")!.Props["inset"].AsVec2()[0]}).");
        }

        // Stack-controlled children refuse Align atomically (LayoutConflict).
        using var invRt = new UiInstance(restored!, cat!.Fonts, catalog: cat);
        invRt.AttachViewport(1280, 720);
        invRt.UpdateLayout();
        UiBatchBuildResult badAlign = UiBatchEditOperations.BuildAlign(restored!, invRt, session.Catalog, locks!, new[] { "tabAll", "tabWeapon" }, UiAlignMode.Top);
        Assert(!badAlign.Ok && badAlign.Diagnostics.Any(static d => d.Code == UiErrorCode.LayoutConflict),
            "M10.1: Align on Stack-controlled children must refuse atomically with LayoutConflict.");
    }

    private static void TestM102ScopedDescribeNarrowRepairFailureHandoffAndDedup(string rpgUiDir)
    {
        var (cat, _) = UiProjectCatalog.LoadFromDirectory(rpgUiDir);
        var policy = new UiSessionPolicy(
            AllowAiDraftWrites: true,
            AiScopeCeiling: new UiEditScope(AllowedNodeIds: new HashSet<string>(StringComparer.Ordinal) { "ItemDetailPanel" }));
        var session = new UiAuthoringSession(policy: policy);
        session.AttachProjectCatalog(cat!);
        var (doc, rev, _) = session.OpenJson(File.ReadAllText(Path.Combine(rpgUiDir, "inventory_screen.ui.json"), Encoding.UTF8));
        UiCommitReceipt lk = session.Commit(new UiCommitRequest(doc!.Id, rev, "locks", new[]
        {
            new UiOperation { Op = UiOpKind.SetLock, Target = "CurrencyBar", LockScope = UiLockScope.Subtree, Locked = true },
            new UiOperation { Op = UiOpKind.SetLock, Target = "EquipmentPanel", LockScope = UiLockScope.Subtree, Locked = true },
        }, UiActorKind.Human));

        using var server = new UiAuthoringServer(session, projectRoot: rpgUiDir);
        using var client = new UiAuthoringClient(server.Discovery);

        string fullRaw = client.CallRaw("ui.describe", static _ => { });
        string scopedRaw = client.CallRaw("ui.describe", w =>
        {
            w.WriteString("document", doc.Id);
            w.WriteString("taskGoal", "retheme_narrow");
            w.WritePropertyName("focusNodes");
            w.WriteStartArray();
            w.WriteStringValue("ItemDetailPanel");
            w.WriteEndArray();
        });
        Assert(Encoding.UTF8.GetByteCount(scopedRaw) < Encoding.UTF8.GetByteCount(fullRaw),
            $"M10.2: scoped ui.describe ({scopedRaw.Length} chars) must shrink payload vs unfiltered describe ({fullRaw.Length} chars).");

        using (JsonDocument sdoc = JsonDocument.Parse(scopedRaw))
        {
            JsonElement tc = sdoc.RootElement.GetProperty("taskContext");
            Assert(tc.GetProperty("document").GetString() == doc.Id &&
                   tc.GetProperty("locks").GetProperty("CurrencyBar").GetArrayLength() > 0 &&
                   tc.GetProperty("compatibleDataPorts").EnumerateObject().Any() &&
                   tc.GetProperty("layout").GetArrayLength() == 4,
                "M10.2: taskContext must include locks, compatibleDataPorts, and 4 responsive viewports.");
        }

        // Narrow-screen repair + idempotent duplicate requestId (0 duplicate writes).
        var req = new UiCommitRequest(doc.Id, lk.Revision, "m102-retheme-narrow", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "ItemDetailPanel", Property = "borderColor", Value = UiPropValue.FromVec4(0.28, 0.72, 0.96, 1) },
            new UiOperation { Op = UiOpKind.SetProperty, Target = "detailActionBtn", Property = "size", Value = UiPropValue.FromVec2(360, 42) },
        }, UiActorKind.Ai);
        UiAutoRepairResult rep = UiAutoRepairEngine.ValidateAndRepair(session, req, new UiEditGrant(AutoCommit: true), UiPreviewDiffEngine.ResponsiveViewports);
        Assert(rep.Ok && rep.Committed && rep.AppliedRepairs.Count >= 1, "M10.2: narrow-screen clipped detailActionBtn auto-repaired and committed.");
        UiAutoRepairResult repDup = UiAutoRepairEngine.ValidateAndRepair(session, req, new UiEditGrant(AutoCommit: true), UiPreviewDiffEngine.ResponsiveViewports);
        Assert(repDup.Ok && repDup.ReplayedFromCache && repDup.Revision == rep.Revision,
            "M10.2: repeated requestId returns cached receipt with 0 duplicate writes.");

        // Failure handoff on locked CurrencyBar: localized, explained, draft preserved, 0 writes.
        var badReq = new UiCommitRequest(doc.Id, rep.Revision, "m102-bad-lock", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "goldLabel", Property = "fontSize", Value = UiPropValue.FromDouble(28) },
        }, UiActorKind.Ai);
        UiAutoRepairResult badRes = UiAutoRepairEngine.ValidateAndRepair(session, badReq, new UiEditGrant(AutoCommit: true));
        Assert(!badRes.Ok && !badRes.Committed && badRes.Revision == rep.Revision &&
               badRes.FailureHandoff is { DraftPreserved: true, FailureStage: "LockOrScope" } &&
               badRes.FailureHandoff.LocalizedNodeIds.Contains("goldLabel") &&
               !string.IsNullOrWhiteSpace(badRes.FailureHandoff.Explanation),
            "M10.2: failed repair must emit localized UiRepairFailureHandoff with DraftPreserved=true and 0 writes.");
    }

    private static void TestM103MultiDocumentReviewAcceptRejectConcurrentEditAndTemplateGate(string rpgUiDir)
    {
        var (cat, _) = UiProjectCatalog.LoadFromDirectory(rpgUiDir);
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowSharedTemplateWrites: false));
        session.AttachProjectCatalog(cat!);
        string raw = File.ReadAllText(Path.Combine(rpgUiDir, "inventory_screen.ui.json"), Encoding.UTF8);
        var (docA, revA, _) = session.OpenJson(raw);
        var (docB, revB, _) = session.OpenJson(raw.Replace("\"id\": \"rpg-inventory-screen\"", "\"id\": \"rpg-inventory-b\""));
        string origB = UiDocumentCodec.Serialize(docB!);

        var queue = new UiReviewHandoffQueue();
        UiReviewProposal propA = queue.Stage(session, "grp-slot-upgrade", new UiCommitRequest(docA!.Id, revA, "pa", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "badgeText", Value = UiPropValue.FromString("DOC-A") },
        }, UiActorKind.Ai, "Update docA weapon badge"));
        UiReviewProposal propB = queue.Stage(session, "grp-slot-upgrade", new UiCommitRequest(docB!.Id, revB, "pb", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "badgeText", Value = UiPropValue.FromString("DOC-B") },
        }, UiActorKind.Ai, "Update docB weapon badge"));

        Assert(propA.Status == UiReviewStatus.Pending && propA.ViewportDeltas.Count == 4 &&
               propA.AffectedInstanceIds.Contains("equipWeaponSlot") &&
               propA.ReferencedAssets.Contains("component:ItemSlot@1.0.0"),
            "M10.3: staged proposal projects 4-viewport deltas, affected instances, and referenced assets.");

        // Accept doc A, Reject doc B -> doc A advances, doc B untouched.
        UiCommitReceipt accA = queue.Accept(session, propA.ProposalId);
        Assert(accA.Ok && queue.Find(propA.ProposalId)!.Status == UiReviewStatus.Accepted, "M10.3: Accept doc A succeeds.");
        Assert(queue.Reject(propB.ProposalId) && queue.Find(propB.ProposalId)!.Status == UiReviewStatus.Rejected, "M10.3: Reject doc B succeeds.");
        session.TryRead(docB.Id, out UiDocument? checkB, out ulong curRevB, out _);
        Assert(curRevB == revB && string.Equals(origB, UiDocumentCodec.Serialize(checkB!), StringComparison.Ordinal),
            "M10.3: Reject doc B writes 0 bytes.");

        // Undo & Redo accepted doc A cleanly via forward revisions!
        UiCommitReceipt undoA = queue.UndoAccepted(session, propA.ProposalId);
        Assert(undoA.Ok && queue.Find(propA.ProposalId)!.Status == UiReviewStatus.Undone, "M10.3: UndoAccepted doc A succeeds.");
        UiCommitReceipt redoA = queue.Redo(session, propA.ProposalId);
        Assert(redoA.Ok && queue.Find(propA.ProposalId)!.Status == UiReviewStatus.Accepted, "M10.3: Redo doc A succeeds.");

        // Concurrent manual edit on doc B causes StaleRevision on stale proposal, then RebaseProposal recovers cleanly!
        UiReviewProposal propB2 = queue.Stage(session, "grp-b-concurrent", new UiCommitRequest(docB.Id, revB, "pb2", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "equipArmorSlot", Property = "badgeText", Value = UiPropValue.FromString("ARM-B") },
        }, UiActorKind.Ai));
        UiCommitReceipt manualB = session.Commit(new UiCommitRequest(docB.Id, revB, "hum-b", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "detailHeading", Property = "fontSize", Value = UiPropValue.FromDouble(16) },
        }, UiActorKind.Human));
        Assert(manualB.Ok, "M10.3: concurrent manual edit on doc B commits.");
        UiCommitReceipt staleB = queue.Accept(session, propB2.ProposalId);
        Assert(!staleB.Ok && staleB.Diagnostics.Any(static d => d.Code == UiErrorCode.StaleRevision) &&
               queue.Find(propB2.ProposalId)!.Status == UiReviewStatus.Conflict,
            "M10.3: stale proposal against concurrent manual edit fails cleanly with StaleRevision.");
        UiReviewProposal? rebasedB = queue.RebaseProposal(session, propB2.ProposalId);
        Assert(rebasedB is not null && rebasedB.Status == UiReviewStatus.Pending && queue.Accept(session, rebasedB.ProposalId).Ok,
            "M10.3: RebaseProposal recovers cleanly after concurrent manual edit.");

        // Shared template write gate: refused by default even when AllowAiDraftWrites=true, allowed ONLY after explicit grant!
        Assert(!UiReviewHandoffQueue.CanModifySharedTemplate(session, "ItemSlot@1.0.0", out UiDiagnostic? tplErr) &&
               tplErr?.Code == UiErrorCode.AuthorizationRequired,
            "M10.3: shared component template edit must require separate AllowSharedTemplateWrites authorization.");
        UiReviewProposal tplProp = queue.Stage(session, "grp-tpl", new UiCommitRequest(docA.Id, redoA.Revision, "ptpl", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "equipArmorSlot", Property = "badgeText", Value = UiPropValue.FromString("TPL") },
        }, UiActorKind.Ai), touchesSharedTemplate: true);
        Assert(tplProp.Status == UiReviewStatus.Conflict && !queue.Accept(session, tplProp.ProposalId).Ok,
            "M10.3: staged shared-template proposal refused without AllowSharedTemplateWrites.");
        session.Policy = session.Policy with { AllowSharedTemplateWrites = true };
        Assert(UiReviewHandoffQueue.CanModifySharedTemplate(session, "ItemSlot@1.0.0", out _) &&
               queue.Accept(session, tplProp.ProposalId).Ok,
            "M10.3: explicit AllowSharedTemplateWrites grants shared template commit.");
    }

    private static void TestM104FourCategoryBenchmarkCostAttributionAndZeroProtectionViolations(string repoRoot)
    {
        UiM10BenchmarkReport report = UiEfficiencyBenchmark.RunAll(repoRoot);
        Assert(report.Schema == UiEfficiencyBenchmark.SchemaId, "M10.4: benchmark schema must be atlantis.ui_m10_benchmark/1.");
        Assert(report.TaskGroups.Count == 4, "M10.4: fixed benchmark must cover all 4 Blueprint Ch. 23 task categories.");
        Assert(report.TaskGroups.First(static g => g.TaskGroup == "menu_authoring") is { FailureCount: 0, TotalOperations: >= 4 },
            "M10.4: menu_authoring group must pass with real batch + handoff operations.");
        Assert(report.TaskGroups.First(static g => g.TaskGroup == "hud_coediting") is { FailureCount: 0, TotalOperations: >= 2 },
            "M10.4: hud_coediting group must pass with real locked co-edit operations.");
        Assert(report.AggregateProtection.TotalViolations == 0,
            $"M10.4: all 6 asset-protection metrics must be 0 (got {report.AggregateProtection.TotalViolations}).");
        Assert(report.PairedComparison.M10AtomicBatchTx < report.PairedComparison.SequentialBatchTxBaseline &&
               report.PairedComparison.BatchUndoReductionPercent >= 50.0,
            "M10.4: M10.1 atomic batch authoring must measurably reduce tx/undo count vs sequential baseline.");
        Assert(report.PairedComparison.ScopedDescribeBytes < report.PairedComparison.UnfilteredDescribeBytes &&
               report.PairedComparison.ContextPayloadReductionPercent > 30.0,
            "M10.4: M10.2 task-scoped ui.describe must measurably shrink payload vs unfiltered describe.");
        Assert(report.TaskGroups.Any(static g => g.FailureCount > 0 && g.Samples.Any(static s => !s.Succeeded && s.FailureReason is not null)),
            "M10.4: failed samples must remain preserved in denominators and sample records.");
        Assert(report.TaskGroups.Any(static g => g.Samples.Any(static s => !s.Applicable)),
            "M10.4: inapplicable workflow combinations must be marked explicitly.");
        Assert(UiEfficiencyBenchmark.ComputeCostPerSuccessfulTask(1000, 0) == "uncomputable",
            "M10.4: zero-success task group must report costPerSuccessfulTask='uncomputable'.");

        string json = UiEfficiencyBenchmark.SerializeJson(report);
        using JsonDocument parsed = JsonDocument.Parse(json);
        Assert(parsed.RootElement.GetProperty("taskGroups").GetArrayLength() == 4, "M10.4: serialized JSON must parse cleanly.");
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("M10 assertion failed: " + msg);
    }
}

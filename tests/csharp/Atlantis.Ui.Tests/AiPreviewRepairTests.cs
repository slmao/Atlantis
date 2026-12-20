using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;

namespace Atlantis.Ui.Tests;

// Verifies Spec 0244 M1/M2: preview-diff, multi-viewport layout probe, bounded auto-repair, and CLI parity (T06/T07).
internal static class AiPreviewRepairTests
{
    public static void Run(string fixturesDir, string? cliDll)
    {
        TestPreviewDiffAndT06ReplayWithSelectiveUndo();
        TestT07AutoRepairOverflowLocksAndIdempotency();
        if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            TestCliParity(cliDll);
    }

    private static void TestPreviewDiffAndT06ReplayWithSelectiveUndo()
    {
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
        var (cat, _) = UiProjectCatalog.Parse("""
        {
          "schema": "atlantis.ui_catalog/1",
          "dataPorts": [
            { "name": "race.lapSeconds", "type": "Double", "sampleValue": "12.35" },
            { "name": "race.remainingGates", "type": "Int", "format": "REMAINING {0}", "sampleValue": "4" }
          ],
          "actions": [{ "name": "race.pause" }]
        }
        """);
        var (hudComp, _) = Core.Components.UiComponentDefinition.Parse("""
        {
          "schema": "atlantis.ui_component/1",
          "id": "RaceHUD",
          "version": "1.2.0",
          "slots": { "stats": { "allowedTypes": ["Counter@1.0.0"], "maxCount": 1 } },
          "parts": { "timer": { "type": "Text", "exposedProps": ["anchor", "inset"] } },
          "root": {
            "id": "root", "type": "Panel", "props": { "size": [1920, 1080] },
            "children": [
              { "id": "timer", "type": "Text", "props": { "anchor": "topLeft", "inset": [20, 20], "size": [220, 32], "text": "0.00s" } },
              { "id": "statsBox", "type": "Stack", "slotTarget": "stats", "props": { "anchor": "topRight", "inset": [24, 72], "size": [260, 80], "direction": "vertical" } }
            ]
          }
        }
        """);
        var (cntComp, _) = Core.Components.UiComponentDefinition.Parse("""
        {
          "schema": "atlantis.ui_component/1",
          "id": "Counter",
          "version": "1.0.0",
          "requiredBindings": ["value"],
          "parts": { "value": { "type": "Text", "exposedProps": ["text", "labelKey"] } },
          "root": { "id": "value", "type": "Text", "props": { "size": [220, 28], "text": "0" } }
        }
        """);
        cat!.Components.Register(hudComp!);
        cat.Components.Register(cntComp!);
        session.AttachProjectCatalog(cat);

        // Start at r42 with RaceHUD@1.2.0.
        var (doc, rev, diags) = session.OpenJson("""
        {
          "schema": "atlantis.ui/1",
          "id": "race-hud",
          "canvas": { "reference": [1920, 1080], "fit": "contain", "respectSafeArea": true },
          "root": {
            "id": "race",
            "component": "RaceHUD@1.2.0",
            "slots": { "stats": [] }
          }
        }
        """, initialRevision: 42);
        TestAssert.True(doc is not null && rev == 42 && diags.Count == 0, "Opened r42 cleanly");

        // r43: Human moves timer to topRight.
        UiCommitReceipt r43 = session.Commit(new UiCommitRequest("race-hud", 42, "human-move-timer", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "anchor", Value = UiPropValue.FromString("topRight") },
            new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "inset", Value = UiPropValue.FromVec2(24, 24) },
        }, UiActorKind.Human, "Move timer"));
        TestAssert.True(r43.Ok && r43.Revision == 43, "r43 human timer move committed");

        // Dry-run preview at r43 must not bump session revision.
        var insertCounterOps = new[]
        {
            new UiOperation { Op = UiOpKind.Insert, Parent = "race", Slot = "stats", Component = "Counter@1.0.0", Ref = "$counter" },
            new UiOperation { Op = UiOpKind.BindData, Target = "$counter", Port = "value", Source = "race.remainingGates" },
        };
        UiPreviewDiffResult preview = UiPreviewDiffEngine.PreviewTransaction(session, new UiCommitRequest("race-hud", 43, "preview-1", insertCounterOps, UiActorKind.Ai));
        TestAssert.True(preview.Ok && preview.BaseRevision == 43 && preview.ProjectedRevision == 44, "Dry-run preview succeeds");
        TestAssert.True(preview.Viewports.Count == 3 && preview.Diff.Count >= 2, "Preview returns 3 viewports and semantic diff");
        session.TryRead("race-hud", out _, out ulong revAfterPreview, out _);
        TestAssert.Equal(43UL, revAfterPreview, "Preview must not mutate revision");

        // Stale r42 commit refused with zero writes (T06).
        UiCommitReceipt stale = session.Commit(new UiCommitRequest("race-hud", 42, "ai-stale", insertCounterOps, UiActorKind.Ai));
        TestAssert.True(!stale.Ok && stale.Diagnostics.Any(d => d.Code == UiErrorCode.StaleRevision), "Stale r42 rejected");

        // r44: AI commits Counter@1.0.0 into stats slot.
        UiCommitReceipt r44 = session.Commit(new UiCommitRequest("race-hud", 43, "ai-add-counter", insertCounterOps, UiActorKind.Ai, "Add counter"));
        TestAssert.True(r44.Ok && r44.Revision == 44, "r44 AI counter committed");

        // Duplicate slot insert refused with SlotOccupied (T06).
        UiCommitReceipt occupied = session.Commit(new UiCommitRequest("race-hud", 44, "ai-dup-slot", insertCounterOps, UiActorKind.Ai));
        TestAssert.True(!occupied.Ok && occupied.Diagnostics.Any(d => d.Code == UiErrorCode.SlotOccupied), "Second insert into maxCount=1 slot refused");

        // r45: Selective undo of AI r44 removes counter while preserving human r43 timer override!
        UiCommitReceipt r45 = session.Undo("race-hud", 44, "undo-ai-r44", targetRevision: 44);
        TestAssert.True(r45.Ok && r45.Revision == 45, "r45 selective undo of AI edit succeeded");
        session.TryRead("race-hud", out UiDocument? finalDoc, out _, out _);
        TestAssert.Equal(0, finalDoc!.Root.Slots["stats"].Count, "AI counter removed by undo");
        TestAssert.Equal("topRight", finalDoc.Root.Overrides["timer"]["anchor"].AsString(), "Human r43 timer override preserved");
    }

    private static void TestT07AutoRepairOverflowLocksAndIdempotency()
    {
        const string menuJson = """
        {
          "schema": "atlantis.ui/1",
          "id": "title-menu",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
          "root": {
            "id": "card",
            "type": "Panel",
            "props": { "anchor": "center", "size": [480, 220] },
            "children": [
              { "id": "title", "type": "Text", "props": { "anchor": "topLeft", "inset": [16, 16], "size": [448, 32], "fontSize": 24, "text": "RUINS ADVENTURE" } },
              { "id": "subtitle", "type": "Text", "props": { "anchor": "topLeft", "inset": [16, 56], "size": [448, 22], "fontSize": 18, "wrap": "none", "text": "COLLECT 10 CRYSTALS TO UNLOCK THE ANCIENT RUINS EXIT GATE" } },
              { "id": "startBtn", "type": "Button", "props": { "anchor": "topLeft", "inset": [16, 140], "size": [260, 44], "label": "START" } }
            ]
          }
        }
        """;

        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
        session.OpenJson(menuJson);
        var viewports = new[]
        {
            new UiViewportSpec("narrow", 800f, 600f),
            new UiViewportSpec("wide", 1280f, 720f),
        };

        // 1. Lock subtitle -> auto-repair must refuse with LockedTarget and make zero writes (T07).
        UiCommitReceipt lockRec = session.Commit(new UiCommitRequest("title-menu", 1, "lock-sub", new[]
        {
            new UiOperation { Op = UiOpKind.SetLock, Target = "subtitle", LockScope = UiLockScope.Subtree, Locked = true },
        }, UiActorKind.Human));
        TestAssert.True(lockRec.Ok && lockRec.Revision == 2, "Locked subtitle");

        UiAutoRepairResult lockedRepair = UiAutoRepairEngine.ValidateAndRepair(
            session,
            new UiCommitRequest("title-menu", 2, "ai-repair-locked", Array.Empty<UiOperation>(), UiActorKind.Ai),
            new UiEditGrant(AutoCommit: true),
            viewports);
        TestAssert.True(!lockedRepair.Ok && !lockedRepair.Committed && lockedRepair.Revision == 2, "Auto-repair refused on locked subtitle");
        TestAssert.True(lockedRepair.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget), "LockedTarget reported");

        // 2. Unlock subtitle -> auto-repair fixes wrap='word' & height across narrow + wide and commits atomically (T07).
        UiCommitReceipt unlockRec = session.Commit(new UiCommitRequest("title-menu", 2, "unlock-sub", new[]
        {
            new UiOperation { Op = UiOpKind.SetLock, Target = "subtitle", LockScope = UiLockScope.Subtree, Locked = false },
        }, UiActorKind.Human));
        TestAssert.True(unlockRec.Ok && unlockRec.Revision == 3, "Unlocked subtitle");

        var grant = new UiEditGrant(new UiEditScope(new HashSet<string> { "subtitle", "card" }), MaxAttempts: 4, AutoCommit: true);
        UiAutoRepairResult repaired = UiAutoRepairEngine.ValidateAndRepair(
            session,
            new UiCommitRequest("title-menu", 3, "ai-repair-ok", Array.Empty<UiOperation>(), UiActorKind.Ai),
            grant,
            viewports);
        TestAssert.True(repaired.Ok && repaired.Committed && repaired.Revision == 4, "Auto-repair succeeded and committed at r4");
        TestAssert.True(repaired.AppliedRepairs.Count > 0, "Applied repair log recorded");
        TestAssert.True(repaired.Preview.Viewports.All(v => !v.HasOverflow && !v.HasClippedInteractive), "Zero overflow on both narrow and wide viewports");

        // 3. Duplicate requestId: same payload replays cached receipt; different payload fails RequestIdConflict (T07).
        UiCommitReceipt dupSame = session.Commit(new UiCommitRequest("title-menu", 4, "ai-idem", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "title", Property = "text", Value = UiPropValue.FromString("RUINS") },
        }, UiActorKind.Ai));
        UiCommitReceipt dupReplay = session.Commit(new UiCommitRequest("title-menu", 4, "ai-idem", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "title", Property = "text", Value = UiPropValue.FromString("RUINS") },
        }, UiActorKind.Ai));
        UiCommitReceipt dupConflict = session.Commit(new UiCommitRequest("title-menu", 4, "ai-idem", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "title", Property = "text", Value = UiPropValue.FromString("OTHER") },
        }, UiActorKind.Ai));
        TestAssert.True(dupSame.Ok && dupReplay.Ok && dupReplay.ReplayedFromCache && dupReplay.Revision == dupSame.Revision, "Idempotent replay returns cached receipt");
        TestAssert.True(!dupConflict.Ok && dupConflict.Diagnostics.Any(d => d.Code == UiErrorCode.RequestIdConflict), "Different payload with same requestId refused");
    }

    private static void TestCliParity(string cliDll)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_ui_m5_cli_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string docPath = Path.Combine(tmpDir, "menu.ui.json");
            File.WriteAllText(docPath, """
            {
              "schema": "atlantis.ui/1",
              "id": "cli-menu",
              "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
              "root": {
                "id": "card", "type": "Panel", "props": { "anchor": "center", "size": [400, 160] },
                "children": [
                  { "id": "sub", "type": "Text", "props": { "anchor": "topLeft", "inset": [12, 12], "size": [376, 20], "fontSize": 18, "wrap": "none", "text": "VERY LONG SUBTITLE THAT EXCEEDS PANEL WIDTH WITHOUT WRAPPING" } }
                ]
              }
            }
            """, new UTF8Encoding(false));
            string txPath = Path.Combine(tmpDir, "tx.json");
            File.WriteAllText(txPath, """{"expectedRevision":1,"requestId":"cli-rep-1","operations":[]}""", new UTF8Encoding(false));

            var (qCode, qOut) = RunDotnet(cliDll, $"query-layout --file \"{docPath}\"");
            TestAssert.Equal(0, qCode, $"CLI query-layout failed: {qOut}");
            using (JsonDocument qJson = JsonDocument.Parse(qOut))
                TestAssert.True(qJson.RootElement.GetProperty("viewports")[0].GetProperty("hasOverflow").GetBoolean(), "CLI query-layout detects overflow");

            var (rdCode, rdOut) = RunDotnet(cliDll, $"read --file \"{docPath}\"");
            TestAssert.Equal(0, rdCode, $"CLI read failed: {rdOut}");
            string digest = JsonDocument.Parse(rdOut).RootElement.GetProperty("fileDigest").GetString()!;

            var (rCode, rOut) = RunDotnet(cliDll, $"validate-repair --file \"{docPath}\" --tx \"{txPath}\" --save --file-digest \"{digest}\"");
            TestAssert.Equal(0, rCode, $"CLI validate-repair failed: {rOut}");
            using (JsonDocument rJson = JsonDocument.Parse(rOut))
                TestAssert.True(rJson.RootElement.GetProperty("committed").GetBoolean(), "CLI validate-repair committed fix");

            var (q2Code, q2Out) = RunDotnet(cliDll, $"query-layout --file \"{docPath}\"");
            TestAssert.Equal(0, q2Code, "CLI query-layout after repair exits 0");
            using (JsonDocument q2Json = JsonDocument.Parse(q2Out))
                TestAssert.True(!q2Json.RootElement.GetProperty("viewports")[0].GetProperty("hasOverflow").GetBoolean(), "Overflow eliminated after CLI repair");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static (int ExitCode, string Stdout) RunDotnet(string dll, string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dll}\" {arguments}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        return (p.ExitCode, string.IsNullOrWhiteSpace(stdout) ? stderr : stdout);
    }
}

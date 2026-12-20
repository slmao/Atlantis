using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Tests;

internal static class SessionConcurrencyTests
{
    public static void RunConcurrencyAndUndo(string fixturesDir)
    {
        var session = new UiAuthoringSession(TestFixtures.CreateRaceCatalog(), TestFixtures.CreateRacePorts(), policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
        string json = File.ReadAllText(Path.Combine(fixturesDir, "race_hud_r42.ui.json"), Encoding.UTF8);
        var (opened, rev, openDiags) = session.OpenJson(json, initialRevision: 42);
        TestAssert.True(opened is not null && openDiags.Count == 0 && rev == 42, "Open race-hud at r42.");

        // r43: Designer moves timer to topRight.
        UiCommitReceipt r43 = session.Commit(new UiCommitRequest(
            "race-hud", 42, "designer-move-timer",
            new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "anchor", Value = UiPropValue.FromString("topRight") },
                new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "inset", Value = UiPropValue.FromVec2(24, 24) },
            },
            UiActorKind.Human, "Move timer to topRight"));
        TestAssert.True(r43.Ok && r43.Revision == 43, "Human edit advances to r43.");

        // Stale AI commit based on r42 -> StaleRevision, zero writes.
        var aiOps = new[]
        {
            new UiOperation
            {
                Op = UiOpKind.Insert, Parent = "race", Slot = "stats", Component = "Counter@1.0.0", Ref = "$counter",
                Props = new Dictionary<string, UiPropValue> { ["labelKey"] = UiPropValue.FromString("race.remaining") },
            },
            new UiOperation { Op = UiOpKind.BindData, Target = "$counter", Port = "value", Source = "race.remainingGates" },
        };
        UiCommitReceipt stale = session.Commit(new UiCommitRequest("race-hud", 42, "ai-add-r42", aiOps, UiActorKind.Ai));
        TestAssert.True(!stale.Ok && stale.Revision == 43, "Stale AI commit must fail without advancing revision.");
        TestAssert.True(stale.Diagnostics.Any(d => d.Code == UiErrorCode.StaleRevision && d.CurrentRevision == 43), "Expected StaleRevision at r43.");
        TestAssert.True(stale.MintedRefs.Count == 0, "Failed commit must not leak minted refs.");

        // r44: AI re-reads r43 and atomically inserts + binds counter in stats slot.
        UiCommitReceipt r44 = session.Commit(new UiCommitRequest("race-hud", 43, "ai-add-r43", aiOps, UiActorKind.Ai, "Add remaining gates counter"));
        TestAssert.True(r44.Ok && r44.Revision == 44, "Re-proposed AI edit succeeds at r44.");
        string counterId = r44.MintedRefs["$counter"];
        TestAssert.True(session.TryRead("race-hud", out UiDocument? doc44, out ulong rev44, out _) && doc44 is not null && rev44 == 44, "Read r44.");
        TestAssert.Equal("topRight", doc44!.Root.Overrides["timer"]["anchor"].AsString(), "Timer stayed at topRight in r44.");
        TestAssert.Equal(1, doc44.Root.Slots["stats"].Count, "Counter inserted in stats slot.");
        TestAssert.Equal("race.remainingGates", doc44.Root.Slots["stats"][0].Bindings["value"], "Counter value bound.");

        // Second insert into full stats slot -> SlotOccupied.
        UiCommitReceipt occupied = session.Commit(new UiCommitRequest("race-hud", 44, "ai-second-counter", aiOps, UiActorKind.Ai));
        TestAssert.True(!occupied.Ok && occupied.Diagnostics.Any(d => d.Code == UiErrorCode.SlotOccupied), "Full stats slot must return SlotOccupied.");

        // r45: Selective undo of AI r44 removes counter while keeping human r43 timer at topRight.
        UiCommitReceipt r45 = session.Undo("race-hud", 44, "undo-ai-r44", targetRevision: 44);
        TestAssert.True(r45.Ok && r45.Revision == 45, "Undo must advance revision to r45.");
        TestAssert.True(session.TryRead("race-hud", out UiDocument? doc45, out _, out _) && doc45 is not null, "Read r45.");
        TestAssert.Equal(0, doc45!.Root.Slots["stats"].Count, "Counter removed at r45.");
        TestAssert.Equal("topRight", doc45.Root.Overrides["timer"]["anchor"].AsString(), "Human timer edit preserved after undoing AI.");

        // Redo restores counter at r46, then human edits counter at r47 -> selective undo of r44 must detect UndoDependencyConflict.
        UiCommitReceipt r46 = session.Redo("race-hud", 45, "redo-ai-r44", targetRevision: 44);
        TestAssert.True(r46.Ok && r46.Revision == 46, "Redo advances to r46.");
        UiCommitReceipt r47 = session.Commit(new UiCommitRequest("race-hud", 46, "human-edit-counter",
            new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = counterId, Property = "labelKey", Value = UiPropValue.FromString("race.left") } },
            UiActorKind.Human));
        TestAssert.True(r47.Ok && r47.Revision == 47, "Human edits AI-inserted counter at r47.");

        UiCommitReceipt conflict = session.Undo("race-hud", 47, "undo-r44-conflict", targetRevision: 44);
        TestAssert.True(!conflict.Ok && conflict.Diagnostics.Any(d => d.Code == UiErrorCode.UndoDependencyConflict && d.NodeId == counterId),
            "Undoing r44 after human edited its inserted node must trigger UndoDependencyConflict.");

        Console.WriteLine("PASS ui-session-concurrency");
    }

    public static void RunAtomicityLocksAndSave(string fixturesDir)
    {
        var session = new UiAuthoringSession(TestFixtures.CreateRaceCatalog(), TestFixtures.CreateRacePorts(), policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
        string tempDir = Path.Combine(Path.GetTempPath(), $"atlantis_ui_m1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string docPath = Path.Combine(tempDir, "race-hud.ui.json");
            File.Copy(Path.Combine(fixturesDir, "race_hud_r42.ui.json"), docPath);
            var (doc, rev, _) = session.OpenFile(docPath);
            TestAssert.True(doc is not null && rev == 1, "Opened temp file at r1.");

            // Atomic rollback when required binding is missing.
            UiCommitReceipt badInsert = session.Commit(new UiCommitRequest(
                "race-hud", 1, "bad-missing-binding",
                new[]
                {
                    new UiOperation { Op = UiOpKind.Insert, Parent = "race", Slot = "stats", Component = "Counter@1.0.0", Ref = "$c" },
                },
                UiActorKind.Ai));
            TestAssert.True(!badInsert.Ok && badInsert.Revision == 1 && badInsert.MintedRefs.Count == 0, "MissingBinding must roll back atomically.");
            TestAssert.True(badInsert.Diagnostics.Any(d => d.Code == UiErrorCode.MissingBinding && d.Property == "value"), "Diagnostic must locate missing 'value'.");

            // Lock protection & AI cannot unlock.
            UiCommitReceipt lockRec = session.Commit(new UiCommitRequest("race-hud", 1, "lock-race-pos",
                new[] { new UiOperation { Op = UiOpKind.SetLock, Target = "race", LockScope = UiLockScope.Position, Locked = true } }, UiActorKind.Human));
            TestAssert.True(lockRec.Ok && lockRec.Revision == 2, "Lock applied at r2.");

            UiCommitReceipt lockedEdit = session.Commit(new UiCommitRequest("race-hud", 2, "ai-move-locked",
                new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "anchor", Value = UiPropValue.FromString("bottomRight") } }, UiActorKind.Ai));
            TestAssert.True(!lockedEdit.Ok && lockedEdit.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget), "Locked position must reject edit.");

            UiCommitReceipt aiUnlock = session.Commit(new UiCommitRequest("race-hud", 2, "ai-unlock",
                new[] { new UiOperation { Op = UiOpKind.SetLock, Target = "race", LockScope = UiLockScope.Position, Locked = false } }, UiActorKind.Ai));
            TestAssert.True(!aiUnlock.Ok && aiUnlock.Diagnostics.Any(d => d.Code == UiErrorCode.ScopeViolation), "AI must not unlock author locks.");

            // Scope guard.
            var narrowScope = new UiEditScope(AllowedNodeIds: new HashSet<string> { "nonexistent" });
            UiCommitReceipt outOfScope = session.Commit(new UiCommitRequest("race-hud", 2, "scope-violation",
                new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "color", Value = UiPropValue.FromVec4(1, 0, 0, 1) } },
                UiActorKind.Ai, Scope: narrowScope));
            TestAssert.True(!outOfScope.Ok && outOfScope.Diagnostics.Any(d => d.Code == UiErrorCode.ScopeViolation), "Out-of-scope write rejected.");

            // Idempotent requestId replay vs conflict.
            var validReq = new UiCommitRequest("race-hud", 2, "idemp-color-1",
                new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "color", Value = UiPropValue.FromVec4(1, 0.8, 0.2, 1) } }, UiActorKind.Ai);
            UiCommitReceipt first = session.Commit(validReq);
            TestAssert.True(first.Ok && !first.ReplayedFromCache && first.Revision == 3, "First idempotent commit succeeds at r3.");
            UiCommitReceipt replay = session.Commit(validReq);
            TestAssert.True(replay.Ok && replay.ReplayedFromCache && replay.Revision == 3, "Duplicate identical requestId replays cached receipt.");
            UiCommitReceipt conflictReq = session.Commit(validReq with
            {
                Operations = new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "color", Value = UiPropValue.FromVec4(0, 1, 0, 1) } },
            });
            TestAssert.True(!conflictReq.Ok && conflictReq.Diagnostics.Any(d => d.Code == UiErrorCode.RequestIdConflict), "Reusing requestId with different payload must return RequestIdConflict.");

            // External file modification protection on Save.
            File.AppendAllText(docPath, "\n", Encoding.UTF8);
            UiSaveResult blockedSave = session.Save("race-hud");
            TestAssert.True(!blockedSave.Ok && blockedSave.Diagnostics.Any(d => d.Code == UiErrorCode.ExternalFileModified), "External disk change must refuse silent overwrite.");
            UiSaveResult copySave = session.Save("race-hud", Path.Combine(tempDir, "race-hud.copy.ui.json"));
            TestAssert.True(copySave.Ok && File.Exists(copySave.Path!), "Save-as copy succeeds atomically.");

            Console.WriteLine("PASS ui-session-atomicity");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}

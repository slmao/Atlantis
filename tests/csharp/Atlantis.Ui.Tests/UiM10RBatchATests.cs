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

// Spec 0269 / ADR 0306 (UI M10-R Batch A): Authoring-level unit & loopback tests for P0-01, P0-03, P0-04, P1-01.
internal static class UiM10RBatchATests
{
    public static void Run(string fixturesDir)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_ui_m10r_a_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            TestUndoableSetThemeAndProtocol(tmpDir);
            TestAuthorizedDocumentPathIsolation(tmpDir);
            TestRecoverableSaveIoFailure(tmpDir);
            TestLoopbackDocumentSavedEvent(tmpDir);
            TestSharedBindingCandidateResolver();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestUndoableSetThemeAndProtocol(string tmpDir)
    {
        var session = new UiAuthoringSession();
        var (doc, rev) = session.NewDocument("theme-undo-doc");
        Assert(rev == 1 && doc.Theme is null, "M10-R Batch A: initial doc has no theme at r1");

        // 1. Insert Button at r2.
        UiCommitReceipt ins = session.Commit(new UiCommitRequest("theme-undo-doc", 1, "ins-btn", new[]
        {
            new UiOperation
            {
                Op = UiOpKind.Insert,
                Parent = "root",
                NodeType = "Button",
                Ref = "$btn",
                Props = new Dictionary<string, UiPropValue> { ["label"] = UiPropValue.FromString("Play") },
            },
        }, UiActorKind.Human, "Insert Play Button"));
        Assert(ins.Ok && ins.Revision == 2, "M10-R Batch A: insert button commits r2");
        string btnId = ins.MintedRefs["$btn"];

        // 2. Apply theme via SetTheme op -> r3; protocol round-trip preserves op + theme specifier.
        var setThemeOp = new UiOperation { Op = UiOpKind.SetTheme, Theme = "DarkTheme@1.0.0" };
        string payload = UiAuthoringProtocol.SerializeCommitRequestPayload(new UiCommitRequest("theme-undo-doc", 2, "req", new[] { setThemeOp }));
        using (JsonDocument parsed = JsonDocument.Parse(payload))
        {
            List<UiOperation> roundTripped = UiAuthoringProtocol.ParseOperations(parsed.RootElement.GetProperty("operations"));
            Assert(roundTripped.Count == 1 && roundTripped[0].Op == UiOpKind.SetTheme && roundTripped[0].Theme == "DarkTheme@1.0.0",
                "M10-R Batch A: SetTheme round-trips through UiAuthoringProtocol");
        }

        Assert(UiThemeRef.TryParse("DarkTheme@1.0.0", null, out UiThemeRef? darkTheme) &&
               session.SetDocumentTheme("theme-undo-doc", darkTheme, out ulong rev3) && rev3 == 3,
            "M10-R Batch A: SetDocumentTheme commits r3 in unified history");

        // 3. Single Undo reverts ONLY theme while keeping the inserted Button intact!
        UiCommitReceipt undo = session.Undo("theme-undo-doc", 3, "undo-theme");
        Assert(undo.Ok && undo.Revision == 4, "M10-R Batch A: Undo after theme succeeds at r4");
        session.TryRead("theme-undo-doc", out UiDocument? afterUndo, out _, out _);
        Assert(afterUndo!.Theme is null && afterUndo.Root.FindNode(btnId) is not null,
            "M10-R Batch A (P1-01): 1 Undo reverts theme only and preserves inserted Button");

        // 4. Redo re-applies theme cleanly!
        UiCommitReceipt redo = session.Redo("theme-undo-doc", 4, "redo-theme");
        Assert(redo.Ok && redo.Revision == 5, "M10-R Batch A: Redo re-applies theme at r5");
        session.TryRead("theme-undo-doc", out UiDocument? afterRedo, out _, out _);
        Assert(afterRedo!.Theme?.Specifier == "DarkTheme@1.0.0", "M10-R Batch A: Redo restores DarkTheme@1.0.0");
    }

    private static void TestAuthorizedDocumentPathIsolation(string tmpDir)
    {
        string pathA = Path.Combine(tmpDir, "hud_original.ui.json");
        string pathB = Path.Combine(tmpDir, "hud_copy.ui.json");
        const string json = """
        {"schema":"atlantis.ui/1","id":"shared-hud","canvas":{"reference":[1280,720],"fit":"contain","respectSafeArea":false},"root":{"id":"root","type":"Panel","props":{"anchor":"stretch"},"children":[{"id":"lbl","type":"Text","props":{"size":[160,32],"text":"Hi"}}]}}
        """;
        File.WriteAllText(pathA, json, new UTF8Encoding(false));
        File.WriteAllText(pathB, json, new UTF8Encoding(false));

        var session = new UiAuthoringSession
        {
            ProjectRoot = tmpDir,
            Policy = new UiSessionPolicy(
                AllowAiDraftWrites: true,
                AllowAiDiskSave: true,
                AuthorizedProjectRoot: tmpDir,
                AuthorizedDocumentId: "shared-hud",
                AuthorizedDocumentPath: pathA),
        };
        session.OpenFile(pathA);
        Assert(session.HasOpenDocumentIdAtDifferentPath("shared-hud", pathB, out string? exPath) &&
               string.Equals(Path.GetFullPath(exPath!), Path.GetFullPath(pathA), StringComparison.OrdinalIgnoreCase),
            "M10-R Batch A (P0-01): detects same-ID file at different canonical path");

        // Original path is authorized for AI commit & save.
        UiCommitReceipt okA = session.Commit(new UiCommitRequest("shared-hud", 1, "ai-a", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "lbl", Property = "text", Value = UiPropValue.FromString("Authorized") },
        }, UiActorKind.Ai));
        Assert(okA.Ok && okA.Revision == 2, "M10-R Batch A: original backing path accepts AI write");

        // Opening copy with same ID at pathB must be rejected by AuthorizedDocumentPath for AI commit & save!
        session.OpenFile(pathB);
        UiCommitReceipt badB = session.Commit(new UiCommitRequest("shared-hud", 1, "ai-b", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "lbl", Property = "text", Value = UiPropValue.FromString("Leaked") },
        }, UiActorKind.Ai));
        Assert(!badB.Ok && badB.Diagnostics.Any(static d => d.Code == UiErrorCode.AuthorizationRequired),
            "M10-R Batch A (P0-01): same-ID copy at different path rejects AI write with AuthorizationRequired");

        UiSaveResult badSave = session.Save("shared-hud", pathB, forceOverwrite: true, actor: UiActorKind.Ai);
        Assert(!badSave.Ok && badSave.Diagnostics.Any(static d => d.Code == UiErrorCode.AuthorizationRequired),
            "M10-R Batch A (P0-01): same-ID copy at different path rejects AI save with AuthorizationRequired");
    }

    private static void TestRecoverableSaveIoFailure(string tmpDir)
    {
        var session = new UiAuthoringSession();
        session.NewDocument("save-err-doc");
        session.Commit(new UiCommitRequest("save-err-doc", 1, "edit-1", new[]
        {
            new UiOperation { Op = UiOpKind.Insert, Parent = "root", NodeType = "Text", Ref = "$t", Props = new Dictionary<string, UiPropValue> { ["text"] = UiPropValue.FromString("KeepMe") } },
        }, UiActorKind.Human));

        string dirAsTarget = Path.Combine(tmpDir, "existing_dir");
        Directory.CreateDirectory(dirAsTarget);
        UiSaveResult failed = session.Save("save-err-doc", dirAsTarget);
        Assert(!failed.Ok && failed.Diagnostics.Count > 0,
            "M10-R Batch A (P1-01): saving to a directory returns recoverable failure diagnostic instead of throwing IOException");

        // Draft remains intact and retry to valid file succeeds cleanly.
        string validPath = Path.Combine(tmpDir, "recovered.ui.json");
        UiSaveResult ok = session.Save("save-err-doc", validPath);
        Assert(ok.Ok && File.Exists(validPath) && File.ReadAllText(validPath, Encoding.UTF8).Contains("KeepMe", StringComparison.Ordinal),
            "M10-R Batch A (P1-01): draft survives save error and retries cleanly to valid file");
    }

    private static void TestLoopbackDocumentSavedEvent(string tmpDir)
    {
        string docPath = Path.Combine(tmpDir, "loop_save.ui.json");
        const string seed = """
        {"schema":"atlantis.ui/1","id":"loop-save","canvas":{"reference":[1280,720],"fit":"contain","respectSafeArea":false},"root":{"id":"root","type":"Panel","props":{"anchor":"stretch"}}}
        """;
        File.WriteAllText(docPath, seed, new UTF8Encoding(false));

        var session = new UiAuthoringSession
        {
            ProjectRoot = tmpDir,
            Policy = new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true, AuthorizedProjectRoot: tmpDir, AuthorizedDocumentId: "loop-save", AuthorizedDocumentPath: docPath),
        };
        session.OpenFile(docPath);

        string? savedDoc = null;
        ulong savedRev = 0;
        using var server = new UiAuthoringServer(session, tmpDir);
        server.DocumentSaved += (d, r, _, _) => { savedDoc = d; savedRev = r; };
        using var client = new UiAuthoringClient(server.Discovery);

        string resp = client.CallRaw("ui.save", w =>
        {
            w.WriteString("document", "loop-save");
            w.WriteString("actor", "Ai");
        });
        using JsonDocument parsed = JsonDocument.Parse(resp);
        Assert(parsed.RootElement.GetProperty("ok").GetBoolean() && savedDoc == "loop-save" && savedRev == 1,
            "M10-R Batch A (P0-03): loopback ui.save fires DocumentSaved outside lock with exact doc and revision");
    }

    private static void TestSharedBindingCandidateResolver()
    {
        string? repoRoot = TryFindRepoRoot();
        Assert(repoRoot is not null, "M10-R Batch A: repo root must be discoverable");
        string racingUi = Path.Combine(repoRoot!, "examples", "csharp", "TimedRacing", "assets", "ui");
        var (cat, diags) = UiProjectCatalog.LoadFromDirectory(racingUi);
        Assert(cat is not null && !diags.Any(static d => d.Severity == UiDiagnosticSeverity.Error),
            "M10-R Batch A: TimedRacing ui_catalog.json loads cleanly");

        IReadOnlyList<UiRequiredBindingCandidateInfo> cands = UiBindingCandidateResolver.ResolveRequiredCandidates(cat, "Counter@1.0.0");
        Assert(cands.Count == 1 && cands[0].RequiresExplicitChoice && cands[0].UniqueDefaultPort is null && cands[0].CompatiblePorts.Count > 1,
            "M10-R Batch A (P0-04): Counter@1.0.0 reports ambiguous multi-candidate ports with no implicit default");
        Assert(cands[0].CompatiblePorts.Any(static p => p.Name == "race.remainingGates"),
            "M10-R Batch A (P0-04): race.remainingGates is present among compatible candidates");
    }

    private static string? TryFindRepoRoot()
    {
        string? dir = Directory.GetCurrentDirectory();
        for (int i = 0; i < 8 && dir is not null; ++i)
        {
            if (Directory.Exists(Path.Combine(dir, "examples", "csharp", "TimedRacing", "assets", "ui"))) return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir is not null; ++i)
        {
            if (Directory.Exists(Path.Combine(dir, "examples", "csharp", "TimedRacing", "assets", "ui"))) return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }
}

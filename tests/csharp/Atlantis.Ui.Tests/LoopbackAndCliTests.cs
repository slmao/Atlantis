using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Tests;

internal static class LoopbackAndCliTests
{
    public static void Run(string fixturesDir, string? cliDll)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"atlantis_ui_rpc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string docPath = Path.Combine(tempDir, "race-hud.ui.json");
            File.Copy(Path.Combine(fixturesDir, "race_hud_r42.ui.json"), docPath);
            string sessionFile = Path.Combine(tempDir, "ui-session.json");

            var session = new UiAuthoringSession(TestFixtures.CreateRaceCatalog(), TestFixtures.CreateRacePorts(), policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
            var (opened, _, _) = session.OpenFile(docPath, initialRevision: 42);
            TestAssert.True(opened is not null, "Opened fixture for loopback server.");

            using (var server = new UiAuthoringServer(session, tempDir, sessionFile))
            {
                TestAssert.True(File.Exists(sessionFile), "Discovery file created.");
                UiSessionDiscovery disc = UiAuthoringServer.LoadDiscoveryFile(sessionFile);
                TestAssert.Equal(UiAuthoringProtocol.ProtocolId, disc.Protocol, "Protocol id matches.");

                // Unauthorized token rejected.
                using (var badClient = new UiAuthoringClient(disc.Port, "wrong-token"))
                {
                    using JsonDocument resp = JsonDocument.Parse(badClient.CallRaw("ui.describe"));
                    TestAssert.True(!resp.RootElement.GetProperty("ok").GetBoolean(), "Bad token rejected.");
                }

                // Simulated Editor + AI clients share one single-writer session over 127.0.0.1.
                using var editorClient = new UiAuthoringClient(disc);
                using var aiClient = new UiAuthoringClient(disc);

                UiCommitReceipt r43 = editorClient.Commit(new UiCommitRequest("race-hud", 42, "ed-move-1",
                    new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "anchor", Value = UiPropValue.FromString("topRight") } },
                    UiActorKind.Human));
                TestAssert.True(r43.Ok && r43.Revision == 43, "Editor client commits r43.");

                var aiOps = new[]
                {
                    new UiOperation { Op = UiOpKind.Insert, Parent = "race", Slot = "stats", Component = "Counter@1.0.0", Ref = "$c", Props = new Dictionary<string, UiPropValue> { ["labelKey"] = UiPropValue.FromString("race.remaining") } },
                    new UiOperation { Op = UiOpKind.BindData, Target = "$c", Port = "value", Source = "race.remainingGates" },
                };
                UiCommitReceipt stale = aiClient.Commit(new UiCommitRequest("race-hud", 42, "ai-stale", aiOps, UiActorKind.Ai));
                TestAssert.True(!stale.Ok && stale.Revision == 43, "AI client sees StaleRevision over loopback.");

                UiCommitReceipt r44 = aiClient.Commit(new UiCommitRequest("race-hud", 43, "ai-ok", aiOps, UiActorKind.Ai));
                TestAssert.True(r44.Ok && r44.Revision == 44, "AI client commits r44 over loopback.");

                // Optional real CLI process attach test when --cli-dll is provided.
                if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
                {
                    var psi = new ProcessStartInfo("dotnet", $"\"{cliDll}\" read --session \"{sessionFile}\" --doc race-hud")
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                    };
                    using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Atlantis.Ui.Cli.");
                    string stdout = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(15000);
                    TestAssert.Equal(0, proc.ExitCode, $"CLI read exited with {proc.ExitCode}: {proc.StandardError.ReadToEnd()}");
                    using JsonDocument cliResp = JsonDocument.Parse(stdout);
                    TestAssert.Equal(44UL, cliResp.RootElement.GetProperty("revision").GetUInt64(), "CLI observed r44 from live server.");
                }

                UiCommitReceipt r45 = editorClient.Undo("race-hud", 44, "ed-undo-r44", targetRevision: 44);
                TestAssert.True(r45.Ok && r45.Revision == 45, "Editor client selectively undoes AI r44 -> r45.");

                var (finalRev, finalJson) = aiClient.Read("race-hud");
                TestAssert.Equal(45UL, finalRev, "AI client reads r45.");
                TestAssert.True(finalJson.Contains("\"topRight\"", StringComparison.Ordinal), "Timer stays at topRight.");
            }

            TestAssert.True(!File.Exists(sessionFile), "Discovery file cleaned up on server Dispose.");
            Console.WriteLine("PASS ui-loopback-cli");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}

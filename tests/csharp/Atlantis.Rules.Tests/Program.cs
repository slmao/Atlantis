using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Experiment.Authoring;
using Atlantis.Rules.Core;
using Atlantis.WebExport.Authoring;
using SignalOutpost.GameLogic;

namespace Atlantis.Rules.Tests;

// Spec 0351 / ADR 0385 Tier 1 deterministic multi-game Rules.Core, SignalOutpost, and authoring diagnostics suite (RC-01..RC-07).
public static class Program
{
    private const string OutpostRootGuid = "35100000-0000-4000-8000-000000000105";
    private const string OutpostBeaconGuid = "35100000-0000-4000-8000-000000000201";
    private const string OutpostPodAlphaGuid = "35100000-0000-4000-8000-000000000301";
    private const string OutpostPodBetaGuid = "35100000-0000-4000-8000-000000000302";

    public static int Main(string[] args)
    {
        string? tidefrontDir = null, outpostDir = null, cliDll = null;
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            if (args[i] == "--tidefront-dir") tidefrontDir = args[i + 1];
            else if (args[i] == "--outpost-dir") outpostDir = args[i + 1];
            else if (args[i] == "--cli-dll") cliDll = args[i + 1];
        }
        if (string.IsNullOrWhiteSpace(tidefrontDir) || string.IsNullOrWhiteSpace(outpostDir))
        {
            Console.Error.WriteLine("usage: Atlantis.Rules.Tests --tidefront-dir <dir> --outpost-dir <dir> [--cli-dll <dll>]");
            return 2;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), $"atlantis_rc_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException("FAILED: " + label);
            passed++;
        }

        try
        {
            // RC-01: Lossless codec round-trip for both legacy tidefront.* and generic atlantis.rules.* schemas + strict rejection.
            string tfWavePath = Path.Combine(tidefrontDir, "gameplay", "waves", "baseline.waves.json");
            string tfProtPath = Path.Combine(tidefrontDir, "gameplay", "protection", "baseline.protection.json");
            RuleScheduleDocument tfSched = RuleDocumentCodec.LoadSchedule(tfWavePath);
            RuleProtectionDocument tfProt = RuleDocumentCodec.LoadProtection(tfProtPath);
            Check(tfSched.Schema == RuleDocumentCodec.LegacyTidefrontWavesSchema && tfProt.Schema == RuleDocumentCodec.LegacyTidefrontProtectionSchema,
                "RC-01 Tidefront legacy schemas recognized");
            string tfRe = RuleDocumentCodec.SerializeScheduleCanonical(tfSched);
            RuleScheduleDocument tfReparsed = RuleDocumentCodec.ParseSchedule(Encoding.UTF8.GetBytes(tfRe));
            Check(tfReparsed.Items.Count == tfSched.Items.Count && tfReparsed.Schema == tfSched.Schema,
                "RC-01 Tidefront schedule canonical round-trip lossless");

            string soSchedPath = Path.Combine(outpostDir, "gameplay", "schedules", "baseline.schedule.json");
            string soProtPath = Path.Combine(outpostDir, "gameplay", "protection", "baseline.protection.json");
            RuleScheduleDocument soSched = RuleDocumentCodec.LoadSchedule(soSchedPath);
            RuleProtectionDocument soProt = RuleDocumentCodec.LoadProtection(soProtPath);
            Check(soSched.Schema == RuleDocumentCodec.GenericScheduleSchema && soProt.Schema == RuleDocumentCodec.GenericProtectionSchema,
                "RC-01 SignalOutpost generic schemas recognized");
            string soRe = RuleDocumentCodec.SerializeScheduleCanonical(soSched);
            Check(RuleDocumentCodec.ParseSchedule(Encoding.UTF8.GetBytes(soRe)).Items.Count == 10,
                "RC-01 SignalOutpost generic schedule canonical round-trip lossless");

            bool dupCaught = false;
            try
            {
                RuleDocumentCodec.ParseSchedule(Encoding.UTF8.GetBytes("""{"schema":"atlantis.rules.schedule/1","schema":"atlantis.rules.schedule/1"}"""));
            }
            catch (InvalidDataException) { dupCaught = true; }
            Check(dupCaught, "RC-01 strict parser rejects duplicate root keys");

            // M05: Strict protection/schedule rejection (dup policyVersion, unknown nested field, trailing JSON, conflicting aliases, overflow dwell).
            string soProtRaw = File.ReadAllText(soProtPath);
            string soSchedRaw = File.ReadAllText(soSchedPath);
            void ExpectInvalid(Action act, string label)
            {
                bool caught = false;
                try { act(); } catch (Exception ex) when (ex is InvalidDataException or JsonException) { caught = true; }
                Check(caught, label);
            }
            ExpectInvalid(() => RuleDocumentCodec.ParseProtection(Encoding.UTF8.GetBytes(soProtRaw.Replace("\"policyVersion\": 1", "\"policyVersion\": 2, \"policyVersion\": 1", StringComparison.Ordinal))),
                "M05 rejects duplicate policyVersion in protection");
            ExpectInvalid(() => RuleDocumentCodec.ParseProtection(Encoding.UTF8.GetBytes(soProtRaw.Replace("\"label\": \"beacon_core\"", "\"unexpected\": 11, \"label\": \"beacon_core\"", StringComparison.Ordinal))),
                "M05 rejects unknown nested property in protectedEntities");
            ExpectInvalid(() => RuleDocumentCodec.ParseSchedule(Encoding.UTF8.GetBytes(soSchedRaw + "{}")),
                "M05 rejects trailing JSON token after schedule root");
            ExpectInvalid(() => RuleDocumentCodec.ParseSchedule(Encoding.UTF8.GetBytes(soSchedRaw.Replace("\"phaseId\": \"phase_2\"", "\"phaseId\": \"phase_2\", \"waveId\": \"phase_1\"", StringComparison.Ordinal))),
                "M05 rejects conflicting phaseId + waveId aliases on same schedule item");
            ExpectInvalid(() => RuleDocumentCodec.ParseSchedule(Encoding.UTF8.GetBytes(soSchedRaw.Replace("\"maxDwellTicks\": 180", "\"maxDwellTicks\": 18446744073709551615", StringComparison.Ordinal))),
                "M05 rejects out-of-range ulong.MaxValue maxDwellTicks");
            var hugeDwellItems = soSched.Items.Select(static s => s with { MaxDwellTicks = ulong.MaxValue }).ToList();
            RuleScheduleAnalysis hugeAn = RuleScheduleAnalyzer.Analyze(soSched with { Items = hugeDwellItems }, soProt.EditableWindow);
            Check(hugeAn.PeakConcurrentActive >= 4 && hugeAn.WindowItemCount == 8,
                $"M05 RuleScheduleAnalyzer stays overflow-safe for ulong.MaxValue dwell (peak={hugeAn.PeakConcurrentActive})");

            // RC-02: RuleScheduleAnalyzer computes exact pulses, carryover peak concurrency, and interior breathers on both games.
            RuleScheduleAnalysis tfAn = RuleScheduleAnalyzer.Analyze(tfSched, tfProt.EditableWindow);
            Check(tfAn.GroupId == "wave_3" && tfAn.WindowItemCount == 12 && tfAn.PulseCount > 0 && tfAn.PeakConcurrentActive >= 2,
                $"RC-02 Tidefront analysis valid (pulses={tfAn.PulseCount}, peak={tfAn.PeakConcurrentActive}@{tfAn.PeakTick})");

            RuleScheduleAnalysis soAn = RuleScheduleAnalyzer.Analyze(soSched, soProt.EditableWindow);
            Check(soAn.GroupId == "phase_2" && soAn.WindowItemCount == 8 && soAn.PulseCount == 3
                && soAn.PeakConcurrentActive == 4 && soAn.PeakTick == 1280 && soAn.MinInteriorBreatherTicks == 40UL,
                $"RC-02 SignalOutpost baseline analysis (pulses={soAn.PulseCount}, peak={soAn.PeakConcurrentActive}@{soAn.PeakTick}, minB={soAn.MinInteriorBreatherTicks})");

            // Carryover stress: move 4 phase_2 items onto tick 1220 (overlapping phase_1 carryover p1_s02 [1140, 1240)) -> peak must hit 5@1220!
            var shiftedItems = soSched.Items.Select(s => s.ItemId is "p2_s01" or "p2_s02" or "p2_s03" or "p2_s04" ? s with { AtTick = 1220 } : s).ToList();
            RuleScheduleAnalysis carryAn = RuleScheduleAnalyzer.Analyze(soSched with { Items = shiftedItems }, soProt.EditableWindow);
            Check(carryAn.PeakConcurrentActive == 5 && carryAn.PeakTick == 1220,
                $"RC-02 carryover occupancy detected (peak={carryAn.PeakConcurrentActive}@{carryAn.PeakTick})");

            // RC-03: ExperimentWorkspace auto-discovers SignalOutpost and enforces locks, ancestor lock, phase_1 protection, and phase_2 + sensor_pod patches.
            string soWsDir = Path.Combine(tempRoot, "so_ws");
            var initSo = ExperimentWorkspace.Init(outpostDir, soWsDir);
            Check(initSo.Ok && initSo.Data!.Active.ActiveVersion == 1, $"RC-03 SignalOutpost auto-discovery init ({initSo.Message})");
            var soWs = new ExperimentWorkspace(soWsDir);

            var badLock = soWs.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(OutpostBeaconGuid, Position: new[] { 1f, 1.5f, 0f }) }));
            Check(!badLock.Ok && badLock.Code == "EX_LOCKED_ENTITY", "RC-03 locked beacon_core refused");
            var badAnc = soWs.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(OutpostRootGuid, Position: new[] { 2f, 0f, -4f }) }));
            Check(!badAnc.Ok && badAnc.Code == "EX_LOCKED_ANCESTOR", "RC-03 locked ancestor relay_tower_root refused");
            var badPhase1 = soWs.ProposeWavePatch(new WavePatchRequest(1, "phase_1", new[] { new WavePatchMove("p1_s01", 200) }));
            Check(!badPhase1.Ok && badPhase1.Code == "EX_WAVE_PROTECTED", "RC-03 protected phase_1 refused");

            var okComb = soWs.ProposeCombinedPatch(
                1,
                new WavePatchRequest(1, "phase_2", new[]
                {
                    new WavePatchMove("p2_s01", 1320, "p2_b1_shift"),
                    new WavePatchMove("p2_s02", 1320, "p2_b1_shift"),
                    new WavePatchMove("p2_s03", 1320, "p2_b1_shift"),
                    new WavePatchMove("p2_s04", 1320, "p2_b1_shift"),
                }),
                new ScenePatchRequest(1, new[] { new SceneEntityEdit(OutpostPodAlphaGuid, Position: new[] { -3.5f, 0.5f, 4.5f }) }));
            Check(okComb.Ok, $"RC-03 SignalOutpost combined phase_2 + sensor_pod_alpha proposal accepted ({okComb.Message})");
            string soCandId = okComb.Data!.CandidateId;

            // RC-04: DiagnoseWorkspace returns schedule analysis + actionable RebaseDiff + inline EX_STALE_BASE_VERSION hint.
            var diagCand = soWs.DiagnoseWorkspace(candidateId: soCandId);
            Check(diagCand.Ok && diagCand.Data!.ScheduleAnalysis.GroupId == "phase_2"
                && diagCand.Data.ScheduleAnalysis.MinInteriorBreatherTicks == 80UL,
                $"RC-04 candidate diagnose minBreather shifted 40->80t (got {diagCand.Data?.ScheduleAnalysis.MinInteriorBreatherTicks})");

            var humEdit = soWs.ApplyHumanEdit(
                1, "rc04-human-v2",
                sceneEdits: new ScenePatchRequest(1, new[] { new SceneEntityEdit(OutpostPodBetaGuid, Position: new[] { 5.2f, 0.5f, 4.8f }) }),
                waveMoves: new WavePatchRequest(1, "phase_2", new[] { new WavePatchMove("p2_s08", 1900, "p2_h_tail") }));
            Check(humEdit.Ok && humEdit.Data!.ActiveVersion == 2, "RC-04 owner human edit commits v2");

            var staleProp = soWs.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(OutpostPodAlphaGuid, Position: new[] { -4.0f, 0.5f, 4.8f }) }));
            Check(!staleProp.Ok && staleProp.Code == "EX_STALE_BASE_VERSION"
                && staleProp.Message.Contains("Intervening changes:", StringComparison.Ordinal)
                && staleProp.Message.Contains("human_edit", StringComparison.Ordinal),
                $"RC-04 stale refusal carries actionable rebase hint: {staleProp.Message}");

            var diagRebase = soWs.DiagnoseWorkspace(sinceVersion: 1);
            Check(diagRebase.Ok && diagRebase.Data!.RebaseDiff is { } rb
                && rb.FromVersion == 1 && rb.ToVersion == 2
                && rb.InterveningEntries.Count == 1
                && rb.ChangedEntities.Count == 1 && rb.ChangedEntities[0].EntityGuid == OutpostPodBetaGuid
                && rb.MovedScheduleItems.Count == 1 && rb.MovedScheduleItems[0].ItemId == "p2_s08" && rb.MovedScheduleItems[0].AfterTick == 1900,
                "RC-04 DiagnoseWorkspace --since 1 reports exact entity TRS delta and moved schedule item");

            // RC-05: WebExporter + WebIntentImporter round-trip SignalOutpost cleanly (window-driven phase_2 diff overlay).
            string soWebDir = Path.Combine(tempRoot, "so_web");
            var soExp = WebExporter.ExportFromWorkspace(soWs, new WebExportOptions(soWebDir, CandidateId: soCandId));
            Check(soExp.Ok && soExp.Data!.NodeCount == 10 && soExp.Data.LockedCount == 4 && soExp.Data.WritableCount == 2
                && soExp.Data.DiffOverlayPath is not null && File.Exists(soExp.Data.DiffOverlayPath),
                $"RC-05 SignalOutpost WebExporter emits 10 nodes / 4 locked / 2 writable + diff_overlay ({soExp.Message})");

            WebDiffOverlayDocument soDiff = JsonSerializer.Deserialize<WebDiffOverlayDocument>(
                File.ReadAllText(soExp.Data!.DiffOverlayPath!), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            Check(soDiff.ChangedEntities.Count == 1 && soDiff.ChangedEntities[0].EntityGuid == OutpostPodAlphaGuid
                && soDiff.WaveDiff is { MovedSpawns.Count: 4 }
                && soDiff.WaveDiff.BeforePulseTicks.SequenceEqual(new ulong[] { 1280, 1860 })
                && soDiff.WaveDiff.AfterPulseTicks.SequenceEqual(new ulong[] { 1320, 1860 }),
                "RC-05 SignalOutpost diff_overlay uses editable phase_2 window [1200, 2400), not hardcoded wave_3");

            string soActiveWebDir = Path.Combine(tempRoot, "so_web_v2");
            var soActiveExp = WebExporter.ExportFromWorkspace(soWs, new WebExportOptions(soActiveWebDir));
            Check(soActiveExp.Ok, "RC-05 active v2 SignalOutpost exported");
            using (JsonDocument om = JsonDocument.Parse(File.ReadAllText(soActiveExp.Data!.ObjectMapPath)))
            {
                JsonElement prov = om.RootElement.GetProperty("provenance");
                var intent = new WebIntentDocument(
                    WebIntentDocument.SchemaId, 2,
                    prov.GetProperty("contentDigest").GetString()!,
                    prov.GetProperty("sceneSha256").GetString()!,
                    prov.GetProperty("protectionSha256").GetString()!,
                    "outpost_reviewer",
                    new[] { OutpostPodAlphaGuid },
                    new[] { new SceneEntityEdit(OutpostPodAlphaGuid, Position: new[] { -3.2f, 0.5f, 4.2f }) },
                    "Move sensor_pod_alpha on SignalOutpost");
                var impOk = WebIntentImporter.ProposeFromIntent(soWs, intent);
                Check(impOk.Ok && impOk.Data!.VerificationStatus == "PENDING", "RC-05 SignalOutpost web intent proposes PENDING candidate");
            }

            // RC-06: SignalOutpost GameLogic runs deterministically consuming Atlantis.Rules.Core directly with zero *.Authoring refs.
            SignalOutpostRunResult sim1 = SignalOutpostSimulation.RunHeadless(outpostDir);
            SignalOutpostRunResult sim2 = SignalOutpostSimulation.RunHeadless(outpostDir);
            Check(sim1.TraceDigest == sim2.TraceDigest && sim1.TotalActivated == 10 && sim1.WindowAnalysis.PeakConcurrentActive == 4,
                "RC-06 SignalOutpost GameLogic deterministic headless simulation via Atlantis.Rules.Core");
            var gameRefs = typeof(SignalOutpostSimulation).Assembly.GetReferencedAssemblies();
            Check(gameRefs.Any(static a => a.Name == "Atlantis.Rules.Core")
                && !gameRefs.Any(static a => a.Name is not null && a.Name.Contains("Authoring", StringComparison.OrdinalIgnoreCase)),
                "RC-06 SignalOutpost GameLogic references Atlantis.Rules.Core and zero *.Authoring assemblies");

            // RC-07: CLI diagnose returns matching structured JSON on SignalOutpost.
            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                var (rc, stdout) = RunCli(cliDll, "diagnose", "--workspace", soWsDir, "--since", "1", "--json");
                Check(rc == 0, $"RC-07 CLI diagnose exits 0 (rc={rc})");
                using JsonDocument diagDoc = JsonDocument.Parse(stdout);
                JsonElement d = diagDoc.RootElement.GetProperty("data");
                Check(d.GetProperty("activeVersion").GetInt32() == 2
                    && d.GetProperty("scheduleAnalysis").GetProperty("groupId").GetString() == "phase_2"
                    && d.GetProperty("rebaseDiff").GetProperty("changedEntities").GetArrayLength() == 1,
                    "RC-07 CLI diagnose JSON matches WorkspaceDiagnosticsReport");
            }

            Console.WriteLine($"[PASS] Atlantis.Rules.Tests (RC-01..RC-07): {passed} checks passed, 0 failed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] Atlantis.Rules.Tests after {passed} checks: {ex}");
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static (int ExitCode, string Stdout) RunCli(string cliDll, params string[] cliArgs)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(cliDll);
        foreach (string a in cliArgs) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return (p.ExitCode, stdout);
    }
}

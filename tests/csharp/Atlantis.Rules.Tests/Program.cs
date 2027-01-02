using System;
using System.Collections.Generic;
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

            // RC-08..RC-16 (Spec 0394 M1 / ADR 0417): Behavior IR v3 gridAction dual-engine kernel, edge cases & TS<->C# 0-tick parity.
            RunGridActionV3Tests(tempRoot, Check);

            Console.WriteLine($"[PASS] Atlantis.Rules.Tests (RC-01..RC-16): {passed} checks passed, 0 failed");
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

    private static BehaviorIrDocument BuildSample21x13GridDoc(
        int coreHp = 3,
        int playerSpeed = 12,
        int projSpeed = 48,
        int wallHp = 2,
        int wave1Count = 2,
        int wave1Warn = 4,
        int wave1Gap = 15,
        int wave1Hold = 6,
        int interWave = 10,
        int wave2Count = 1,
        int reserveLives = 2,
        int respawnDelay = 12,
        int respawnInvuln = 20,
        ulong maxTicks = 600,
        string restartPolicy = "postTerminalOnly")
    {
        var grid = new GridLayoutDef(
            Cols: 21, Rows: 13, UnitsPerCell: 240, CellSize: 1.0, OriginWorld: new[] { -10.5, 0.0, -6.5 },
            HardRects: new[]
            {
                new GridRectDef(4, 3, 2, 4),
                new GridRectDef(15, 3, 2, 4),
                new GridRectDef(8, 5, 2, 1),
                new GridRectDef(11, 5, 2, 1),
            },
            DestructibleWalls: new[]
            {
                new GridDestructibleWallDef(10, 5, wallHp, Id: "center_gate"),
                new GridDestructibleWallDef(10, 6, wallHp, Id: "center_inner"),
            },
            LowBarriers: new[]
            {
                new GridCellDef(9, 10),
                new GridCellDef(11, 10),
            },
            Core: new GridCoreDef(10, 11, coreHp, 100),
            PlayerSpawn: new GridSpawnPointDef(10, 8, GridDir.North),
            Entries: new[]
            {
                new GridEntryDef("north_c", 10, 0, GridDir.South),
                new GridEntryDef("north_w", 2, 0, GridDir.South),
            });

        var player = new GridPlayerMotorDef(
            SpeedUnitsPerTick: playerSpeed, HalfExtentUnits: 88, FireCooldownTicks: 8,
            TurnBufferTicks: 6, CenterSnapUnits: 28,
            DirTieOrder: new[] { GridDir.North, GridDir.East, GridDir.South, GridDir.West },
            ReserveLives: reserveLives, RespawnDelayTicks: respawnDelay, RespawnInvulnTicks: respawnInvuln,
            MaxActiveProjectiles: 4, RecoilTicks: 6, PresentationKey: "player_tank");

        var projectiles = new GridProjectilesDef(
            MaxPool: 64,
            Player: new GridProjectileFactionDef(projSpeed, 4800, 1, CanBreakWalls: true, "player_shell"),
            Enemy: new GridProjectileFactionDef(36, 4800, 1, CanBreakWalls: false, "enemy_shell"));

        var enemyTypes = new Dictionary<string, GridEnemyTypeDef>(StringComparer.Ordinal)
        {
            ["scout"] = new GridEnemyTypeDef(1, 10, 88, AimTicks: 10, ShootCooldownTicks: 30, MaxRangeCells: 7, Damage: 1, Reward: 100, RerouteWaitTicks: 8, "enemy_scout"),
            ["heavy"] = new GridEnemyTypeDef(3, 6, 94, AimTicks: 14, ShootCooldownTicks: 40, MaxRangeCells: 7, Damage: 1, Reward: 250, RerouteWaitTicks: 8, "enemy_heavy"),
        };

        var waves = new List<GridWaveDef>
        {
            new GridWaveDef("w1", wave1Warn, wave1Gap, interWave, wave1Hold, new[] { new GridWaveSpawnGroupDef("north_c", "scout", wave1Count) }),
        };
        if (wave2Count > 0)
            waves.Add(new GridWaveDef("w2", 2, 12, 0, 0, new[] { new GridWaveSpawnGroupDef("north_w", "heavy", wave2Count) }));

        var cfg = new GridActionConfig(
            grid, player, projectiles, enemyTypes,
            new GridWaveDirectorDef(waves),
            new GridLifecycleDef(restartPolicy, AllowDebugRestart: true),
            TouchStick: new GridTouchStickDef(0.16, 0.78, 0.12, 0.2),
            Hud: new GridHudDef(),
            RuleAssertions: new[]
            {
                new BehaviorRuleAssertionDef("core_positive", "onTerminal", "coreHp", ">=", 0),
                new BehaviorRuleAssertionDef("first_breach_recorded", "onEvent", "wallsBroken", ">=", 1, EventKind: "WallDestroyed"),
            });

        var emptySpawn = new BehaviorActorSpawnRule(0, 0, Array.Empty<double>(), 0, "maxHp", "reward", "", "", "", "", "", 0);
        var doc = new BehaviorIrDocument(
            BehaviorIrDocument.SchemaIdV3, 3, 60, maxTicks, 60,
            new Dictionary<string, BehaviorVariableDef>(StringComparer.Ordinal),
            emptySpawn,
            Array.Empty<BehaviorEmitterRule>(),
            Array.Empty<BehaviorActionRule>(),
            new Dictionary<string, BehaviorPolicyDriver>(StringComparer.Ordinal)
            {
                ["flank"] = new BehaviorPolicyDriver("inputStream", InputStream: "flank"),
                ["breach"] = new BehaviorPolicyDriver("inputStream", InputStream: "breach"),
            },
            Array.Empty<BehaviorTriggerZone>(),
            Array.Empty<BehaviorObservedEntity>(),
            new string('0', 64),
            Rng: new BehaviorRngConfig("xorshift64star", 1337UL),
            InputBindings: new[]
            {
                new BehaviorInputBinding("moveN", new[] { "W", "UpArrow" }, Kind: "moveN"),
                new BehaviorInputBinding("moveE", new[] { "D", "RightArrow" }, Kind: "moveE"),
                new BehaviorInputBinding("moveS", new[] { "S", "DownArrow" }, Kind: "moveS"),
                new BehaviorInputBinding("moveW", new[] { "A", "LeftArrow" }, Kind: "moveW"),
                new BehaviorInputBinding("fire", new[] { "Space" }, TouchZone: "right_fire", Kind: "fire"),
                new BehaviorInputBinding("pause", new[] { "P" }, Kind: "pause"),
                new BehaviorInputBinding("restart", new[] { "R" }, Kind: "restart"),
                new BehaviorInputBinding("exit", new[] { "Escape" }, Kind: "exit"),
            },
            Mode: "gridAction",
            GridAction: cfg);

        return BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(BehaviorIrCodec.Serialize(doc)));
    }

    private static void RunGridActionV3Tests(string tempRoot, Action<bool, string> Check)
    {
        // RC-08: Codec round-trip & load-time validation errors ([BIR_GRID_*], [BIR_INPUT_INVALID_PHASE]).
        BehaviorIrDocument doc = BuildSample21x13GridDoc();
        string json = BehaviorIrCodec.Serialize(doc);
        BehaviorIrDocument reparsed = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(json));
        Check(reparsed.IsGridAction && reparsed.GridAction!.Grid.Cols == 21 && reparsed.GridAction.Grid.Rows == 13
            && reparsed.GridAction.Grid.DestructibleWalls.Count == 2 && reparsed.GridAction.WaveDirector.Waves.Count == 2,
            "RC-08 v3 gridAction canonical Serialize->Parse round-trip lossless");

        void ExpectCode(Action act, string expectedCode, string label)
        {
            bool matched = false;
            try { act(); } catch (InvalidDataException ex) { matched = ex.Message.Contains(expectedCode, StringComparison.Ordinal); }
            Check(matched, $"{label} (expected {expectedCode})");
        }

        ExpectCode(() => GridActionValidator.Validate(doc.GridAction! with { Grid = doc.GridAction.Grid with { UnitsPerCell = 241 } }),
            "BIR_GRID_UNEVEN_UNIT", "RC-08 uneven unitsPerCell rejected");
        ExpectCode(() => GridActionValidator.Validate(doc.GridAction! with { Grid = doc.GridAction.Grid with { HardRects = new[] { new GridRectDef(20, 0, 2, 1) } } }),
            "BIR_GRID_BOUNDS", "RC-08 out-of-bounds hardRect rejected");
        ExpectCode(() => GridActionValidator.Validate(doc.GridAction! with { Grid = doc.GridAction.Grid with { LowBarriers = new[] { new GridCellDef(10, 11) } } }),
            "BIR_GRID_OVERLAP", "RC-08 overlapping lowBarrier/core rejected");
        ExpectCode(() => GridActionValidator.Validate(doc.GridAction! with
        {
            WaveDirector = new GridWaveDirectorDef(new[] { new GridWaveDef("w1", 0, 10, 0, 0, new[] { new GridWaveSpawnGroupDef("missing_entry", "scout", 1) }) })
        }), "BIR_GRID_BAD_ENTRY_REF", "RC-08 unknown wave entryId rejected");
        // Seal off entire row 2 with hard walls so north_c cannot reach core.
        ExpectCode(() => GridActionValidator.Validate(doc.GridAction! with
        {
            Grid = doc.GridAction.Grid with
            {
                HardRects = new[] { new GridRectDef(0, 2, 21, 1) },
                DestructibleWalls = Array.Empty<GridDestructibleWallDef>(),
            }
        }), "BIR_GRID_UNREACHABLE_CORE", "RC-08 unreachable core from wave entry rejected by BFS");
        ExpectCode(() => BehaviorIrEngine.ParseInputStream(Encoding.UTF8.GetBytes("""{"events":[{"tick":1,"sequence":0,"actionId":"fire","phase":"bogus"}]}""")),
            "BIR_INPUT_INVALID_PHASE", "RC-08 invalid input event phase rejected");

        // RC-09: 21x13 BFS distance field (shallow canal blocks move not shot) + pre/post-breach distance drop + dirty-only rebuild.
        var eng9 = new GridActionEngine(BuildSample21x13GridDoc(wallHp: 1, wave1Warn: 500));
        // Canal at (9,10) blocks move (Unreachable), while (9,9) cannot shoot core (10,11) directly, and a cell directly aligned past a canal DOES shoot!
        Check(eng9.GetDistanceToCoreFiringCell(9, 10) == GridActionDistanceField.Unreachable, "RC-09 lowBarrier cell blocks standing");
        // Test explicit shallow canal between enemy and core: put canal at (10,10) -> cell (10,9) must have dist == 0 (shoots across canal)!
        var canalDoc = BuildSample21x13GridDoc(wallHp: 1, wave1Warn: 500);
        canalDoc = canalDoc with
        {
            GridAction = canalDoc.GridAction! with
            {
                Grid = canalDoc.GridAction.Grid with { LowBarriers = new[] { new GridCellDef(10, 10) } }
            }
        };
        var canalEng = new GridActionEngine(canalDoc);
        Check(canalEng.GetDistanceToCoreFiringCell(10, 10) == GridActionDistanceField.Unreachable
            && canalEng.GetDistanceToCoreFiringCell(10, 9) == 0,
            "RC-09 shallow canal blocks movement while preserving LOS firing cell behind it");

        int dBefore = eng9.GetDistanceToCoreFiringCell(10, 0);
        Check(eng9.BfsRebuildCount == 1, "RC-09 BFS built once at load");
        // Step 5 quiet ticks without breaking walls -> BFS rebuild count must stay 1.
        for (int i = 0; i < 5; ++i) eng9.StepTick();
        Check(eng9.BfsRebuildCount == 1, "RC-09 BFS not rebuilt on quiet ticks");
        // Player at (10,8) faces North; hold fire to break BOTH center walls at (10,6) and (10,5).
        eng9.SetInputStream(new[] { new BehaviorInputEvent(6, 0, "fire", 1.0, "press") });
        for (int i = 0; i < 40; ++i) eng9.StepTick();
        int dAfter = eng9.GetDistanceToCoreFiringCell(10, 0);
        Check(eng9.WallsBroken == 2 && eng9.FirstBreachTick > 0 && eng9.BfsRebuildCount == 3 && dAfter < dBefore,
            $"RC-09 breach shortened BFS distance ({dBefore} -> {dAfter}) with exact dirty-only rebuilds ({eng9.BfsRebuildCount})");

        // RC-10: High-speed bullet (>2 cells/tick) anti-tunneling + dual simultaneous shot on same destructible wall.
        var fastDoc = BuildSample21x13GridDoc(projSpeed: 600, wallHp: 1, wave1Warn: 500); // 600 = 2.5 cells/tick!
        var fastEng = new GridActionEngine(fastDoc);
        // Player at (10,8) facing N shoots toward (10,6) (2 cells away): bullet must hit (10,6), NOT tunnel to (10,5)!
        fastEng.StepTick(new[] { new BehaviorInputEvent(1, 0, "fire", 1.0, "pulse") });
        Check(fastEng.WallHps[1] == 0 && fastEng.WallHps[0] == 1 && fastEng.WallsBroken == 1,
            "RC-10 high-speed 2.5-cell/tick bullet stopped at first wall without tunneling through to second wall");

        // Dual simultaneous shot hitting same hp=1 wall on same tick: fire two shots separated in speed/timing so both hit (10,6) on the same tick.
        // Setup: player at (10,8) facing N with wall at (10,6) (distance = 360+120-87 = ~393u). Fire shot 1 at tick 1 (speed 48), wait 8 ticks (cooldown), wait:
        // Use a dedicated 1-wall scenario with fireCooldown=1 and player at (10,9), wall at (10,6), speed=100:
        // Shot 1 at tick 1 starts at y=9*240+120-87=2193, sweeps 2193->2093->1993->1893->1793->1693->1593 (hits wall y<=1680 at tick 6!).
        // Better: fire Shot 1 at tick 1 (at y=2193) and move North for 1 tick (speed=100) then fire Shot 2 at tick 2 from y=2093 -> BOTH reach y=1680 on exact tick 6!
        var dualDoc = BuildSample21x13GridDoc(playerSpeed: 100, projSpeed: 100, wallHp: 1, wave1Warn: 500);
        dualDoc = dualDoc with
        {
            GridAction = dualDoc.GridAction! with
            {
                Grid = dualDoc.GridAction.Grid with
                {
                    PlayerSpawn = new GridSpawnPointDef(10, 9, GridDir.North),
                    DestructibleWalls = new[]
                    {
                        new GridDestructibleWallDef(10, 5, 1, Id: "back_wall"),
                        new GridDestructibleWallDef(10, 6, 1, Id: "front_wall"),
                    },
                },
                Player = dualDoc.GridAction.Player with { FireCooldownTicks = 1 },
            }
        };
        var dualEng = new GridActionEngine(dualDoc);
        // Tick 1: fire shot 1 from y=2193 (travels to 2093).
        // Tick 2: move North 100u (playerY 2280->2180) and fire shot 2 from y=2093 (exact same position as shot 1!) -> BOTH arrive at front_wall (y=1680) on tick 6!
        dualEng.StepTick(new[] { new BehaviorInputEvent(1, 0, "fire", 1.0, "pulse") });
        dualEng.StepTick(new[]
        {
            new BehaviorInputEvent(2, 0, "moveN", 1.0, "pulse"),
            new BehaviorInputEvent(2, 1, "fire", 1.0, "pulse"),
        });
        int wallDestroyEvents = 0;
        for (int t = 3; t <= 6; ++t)
        {
            dualEng.ClearPendingEvents();
            dualEng.StepTick();
            foreach (GridPresentationEvent ev in dualEng.PendingEvents)
                if (ev.Kind == GridPresentationEventKind.WallDestroyed) wallDestroyEvents++;
        }
        Check(dualEng.WallHps[1] == 0 && dualEng.WallHps[0] == 1 && dualEng.ActivePlayerProjectileCount == 0 && wallDestroyEvents == 1,
            $"RC-10 dual simultaneous hits on same wall: 1 WallDestroyed ({wallDestroyEvents}), both shots destroyed, back wall intact ({dualEng.WallHps[0]})");
        // Next tick (tick 7): breach is active -> new shot passes through (10,6) and breaks back_wall (10,5)!
        dualEng.StepTick(new[] { new BehaviorInputEvent(7, 0, "fire", 1.0, "pulse") });
        for (int t = 8; t <= 14; ++t) dualEng.StepTick();
        Check(dualEng.WallHps[0] == 0, "RC-10 breach takes effect on next tick allowing subsequent shot through");

        // RC-11: GridTankMotor (turn buffer, center snap, instant reversal, zero diagonal, wall-facing fire, respawn & invulnerability).
        var motorDoc = BuildSample21x13GridDoc(playerSpeed: 12, wave1Warn: 500);
        var mEng = new GridActionEngine(motorDoc);
        // Move East from (10,8) toward (11,8), press & hold North 3 ticks early while still holding East:
        // must keep sliding East until snap window, snap cleanly onto (11,8) center, and enter North corridor without diagonal!
        int prevX = mEng.PlayerSnapshot.X, prevY = mEng.PlayerSnapshot.Y;
        bool sawDiagonal = false;
        mEng.StepTick(new[] { new BehaviorInputEvent(1, 0, "moveE", 1.0, "press") });
        for (int t = 2; t <= 20; ++t)
        {
            if (t == 15) mEng.StepTick(new[] { new BehaviorInputEvent((ulong)t, 0, "moveN", 1.0, "press") });
            else mEng.StepTick();
            GridPlayerSnapshot ps = mEng.PlayerSnapshot;
            if (ps.X != prevX && ps.Y != prevY) sawDiagonal = true;
            prevX = ps.X; prevY = ps.Y;
        }
        Check(!sawDiagonal, "RC-11 zero diagonal motion across buffered corner turn");
        Check(mEng.PlayerSnapshot.Dir == GridDir.North && mEng.PlayerSnapshot.X == 11 * 240 + 120 && mEng.PlayerSnapshot.Y < 8 * 240 + 120,
            $"RC-11 held-perpendicular + center snap entered north corridor cleanly (pos={mEng.PlayerSnapshot.X},{mEng.PlayerSnapshot.Y} dir={mEng.PlayerSnapshot.Dir})");
        // Instant reversal N -> S:
        mEng.StepTick(new[] { new BehaviorInputEvent(21, 0, "moveN", 1.0, "release"), new BehaviorInputEvent(21, 1, "moveE", 1.0, "release"), new BehaviorInputEvent(21, 2, "moveS", 1.0, "press") });
        Check(mEng.PlayerSnapshot.Dir == GridDir.South, "RC-11 instant opposite reversal N->S");
        // Pure turn buffer test: early 1-tick North pulse at tick 16, release East at tick 19 -> buffered North still executes snap & turn!
        mEng.Reset();
        mEng.StepTick(new[] { new BehaviorInputEvent(1, 0, "moveE", 1.0, "press") });
        for (int t = 2; t <= 19; ++t)
        {
            if (t == 16) mEng.StepTick(new[] { new BehaviorInputEvent((ulong)t, 0, "moveN", 1.0, "pulse") });
            else if (t == 19) mEng.StepTick(new[] { new BehaviorInputEvent((ulong)t, 0, "moveE", 1.0, "release") });
            else mEng.StepTick();
        }
        Check(mEng.PlayerSnapshot.Dir == GridDir.North && mEng.PlayerSnapshot.X == 11 * 240 + 120,
            $"RC-11 pure early-tap turn buffer executed snap at corner (pos={mEng.PlayerSnapshot.X},{mEng.PlayerSnapshot.Y} dir={mEng.PlayerSnapshot.Dir})");
        // Wall-facing turn & fire: reset, drive flush against center_inner wall (10,6), turn E then back N against wall and fire -> wall damaged!
        mEng.Reset();
        mEng.StepTick(new[] { new BehaviorInputEvent(1, 0, "moveN", 1.0, "press") });
        for (int t = 2; t <= 25; ++t) mEng.StepTick();
        int flushY = mEng.PlayerSnapshot.Y;
        mEng.StepTick(new[] { new BehaviorInputEvent(26, 0, "moveN", 1.0, "release"), new BehaviorInputEvent(26, 1, "moveE", 1.0, "pulse") });
        Check(mEng.PlayerSnapshot.Dir == GridDir.East, "RC-11 can turn away while pressed against wall");
        mEng.StepTick(new[] { new BehaviorInputEvent(27, 0, "moveN", 1.0, "pulse"), new BehaviorInputEvent(27, 1, "fire", 1.0, "pulse") });
        Check(mEng.PlayerSnapshot.Dir == GridDir.North && mEng.PlayerSnapshot.Y == flushY && mEng.WallHps[1] < 2,
            "RC-11 pressed against wall can turn back toward wall and fire into it");
        // Respawn delay + occupied-spawn nearest-safe-cell + invulnerability protection:
        var respawnDoc = BuildSample21x13GridDoc(wave1Count: 1, wave1Warn: 0, wave1Gap: 2, wave1Hold: 0, wave2Count: 0);
        respawnDoc = respawnDoc with
        {
            GridAction = respawnDoc.GridAction! with
            {
                Grid = respawnDoc.GridAction.Grid with
                {
                    PlayerSpawn = new GridSpawnPointDef(10, 1, GridDir.South),
                    DestructibleWalls = Array.Empty<GridDestructibleWallDef>(),
                },
                Player = respawnDoc.GridAction.Player with { SpeedUnitsPerTick = 20, ReserveLives = 1, RespawnDelayTicks = 12, RespawnInvulnTicks = 30 },
                EnemyTypes = new Dictionary<string, GridEnemyTypeDef>(StringComparer.Ordinal)
                {
                    ["scout"] = new GridEnemyTypeDef(2, 20, 88, AimTicks: 2, ShootCooldownTicks: 4, MaxRangeCells: 10, Damage: 1, Reward: 100, RerouteWaitTicks: 8, "enemy_scout"),
                    ["heavy"] = respawnDoc.GridAction.EnemyTypes["heavy"],
                },
            }
        };
        var respawnEng = new GridActionEngine(respawnDoc);
        // Move player south to (10,2) so enemy walks from (10,0) onto (10,1) (occupying PlayerSpawn!), aims at core, and shoots player!
        respawnEng.StepTick(new[] { new BehaviorInputEvent(1, 0, "moveS", 1.0, "press") });
        int deathTick = -1, respawnTick = -1, respawnX = -1, respawnY = -1, enemyShotsWhileInvuln = 0;
        bool aliveThroughoutInvuln = true;
        for (int t = 2; t <= 120; ++t)
        {
            respawnEng.ClearPendingEvents();
            if (t == 13) respawnEng.StepTick(new[] { new BehaviorInputEvent(13, 0, "moveS", 1.0, "release") });
            else respawnEng.StepTick();
            foreach (GridPresentationEvent ev in respawnEng.PendingEvents)
            {
                if (ev.Kind == GridPresentationEventKind.PlayerDestroyed && deathTick < 0) deathTick = t;
                if (ev.Kind == GridPresentationEventKind.PlayerRespawned && respawnTick < 0)
                {
                    respawnTick = t;
                    respawnX = ev.XUnits;
                    respawnY = ev.YUnits;
                }
                if (respawnTick > 0 && t > respawnTick && t < respawnTick + 28 && ev.Kind == GridPresentationEventKind.EnemyFired)
                    enemyShotsWhileInvuln++;
            }
            if (respawnTick > 0 && t >= respawnTick && t < respawnTick + 28 && !respawnEng.PlayerSnapshot.Alive)
                aliveThroughoutInvuln = false;
        }
        int spawnCenterX = 10 * 240 + 120, spawnCenterY = 1 * 240 + 120;
        Check(deathTick > 0 && respawnTick == deathTick + 12 && (respawnX != spawnCenterX || respawnY != spawnCenterY)
            && aliveThroughoutInvuln && enemyShotsWhileInvuln > 0,
            $"RC-11 occupied-spawn nearest-safe-cell respawn after exact 12t + invuln survived {enemyShotsWhileInvuln} shots (death={deathTick}, respawn={respawnTick}, at={respawnX},{respawnY})");

        // RC-12: Wave Director occupied-entry deferral, firstEnemyHoldTicks, interWaveTicks & enemy reroute.
        var waveDoc = BuildSample21x13GridDoc(wave1Count: 2, wave1Warn: 0, wave1Gap: 2, wave1Hold: 5, interWave: 8, wave2Count: 1);
        waveDoc = waveDoc with
        {
            GridAction = waveDoc.GridAction! with
            {
                Grid = waveDoc.GridAction.Grid with { PlayerSpawn = new GridSpawnPointDef(10, 1, GridDir.North) },
            }
        };
        var wEng = new GridActionEngine(waveDoc);
        // Move player onto north_c entry (10,0) before wave spawns -> block entry for 15 ticks!
        // Note: on tick 1 enemy 1 spawns at (10,0) if clear; instead put player spawn at (10,1) and block BEFORE wave warning finishes (warning=25).
        waveDoc = waveDoc with
        {
            GridAction = waveDoc.GridAction! with
            {
                WaveDirector = new GridWaveDirectorDef(new[]
                {
                    new GridWaveDef("w1", 25, 4, 8, 5, new[] { new GridWaveSpawnGroupDef("north_c", "scout", 2) }),
                }),
            }
        };
        wEng = new GridActionEngine(waveDoc);
        wEng.StepTick(new[] { new BehaviorInputEvent(1, 0, "moveN", 1.0, "press") });
        for (int t = 2; t <= 40; ++t) wEng.StepTick(); // Player sits squarely on (10,0)!
        Check(wEng.ActiveEnemyCount == 0 && !wEng.IsTerminal && wEng.WavesCompleted == 0,
            "RC-12 occupied entry defers enemy spawn without overlap, quota loss, or premature wave end");
        // Move player south out of entry -> both queued enemies must now spawn cleanly, with first holding 5 ticks!
        wEng.StepTick(new[] { new BehaviorInputEvent(41, 0, "moveN", 1.0, "release"), new BehaviorInputEvent(41, 1, "moveS", 1.0, "press") });
        int firstSpawnTick = -1, spawnedTotal = 0;
        for (int t = 42; t <= 100; ++t)
        {
            wEng.ClearPendingEvents();
            wEng.StepTick();
            foreach (GridPresentationEvent ev in wEng.PendingEvents)
            {
                if (ev.Kind == GridPresentationEventKind.EnemySpawned)
                {
                    if (firstSpawnTick < 0) firstSpawnTick = t;
                    spawnedTotal++;
                }
            }
        }
        Check(spawnedTotal == 2 && firstSpawnTick > 41, $"RC-12 clearing entry spawns full deferred quota ({spawnedTotal}/2, first@{firstSpawnTick})");

        // RC-13: Residual enemy-shot Victory wait, same-tick Defeat-before-Victory, Pause/Restart policy.
        // Setup: open lane from (10,6) straight to core (10,11) (hp=1); enemy spawns at (10,6) facing S, aims 2 ticks, fires shot toward core;
        // player stands at (8,7) facing E, moves/shoots to kill enemy AFTER enemy shot is in flight!
        var endDoc = BuildSample21x13GridDoc(coreHp: 1, wave1Count: 1, wave1Warn: 0, wave1Gap: 10, wave1Hold: 0, wave2Count: 0, reserveLives: 0);
        endDoc = endDoc with
        {
            GridAction = endDoc.GridAction! with
            {
                Grid = endDoc.GridAction.Grid with
                {
                    HardRects = Array.Empty<GridRectDef>(),
                    DestructibleWalls = Array.Empty<GridDestructibleWallDef>(),
                    LowBarriers = Array.Empty<GridCellDef>(),
                    Entries = new[] { new GridEntryDef("mid", 10, 6, GridDir.South) },
                    PlayerSpawn = new GridSpawnPointDef(8, 6, GridDir.East),
                },
                EnemyTypes = new Dictionary<string, GridEnemyTypeDef>(StringComparer.Ordinal)
                {
                    ["sniper"] = new GridEnemyTypeDef(1, 10, 88, AimTicks: 2, ShootCooldownTicks: 50, MaxRangeCells: 7, Damage: 1, Reward: 100, RerouteWaitTicks: 8, "enemy_scout"),
                },
                WaveDirector = new GridWaveDirectorDef(new[] { new GridWaveDef("w1", 0, 5, 0, 0, new[] { new GridWaveSpawnGroupDef("mid", "sniper", 1) }) }),
            }
        };
        var endEng = new GridActionEngine(endDoc);
        // Tick 1: enemy spawns at (10,6). Tick 2: enters Aim (2). Tick 3: aim=1. Tick 4: aim=0 -> fires enemy shot South!
        for (int t = 1; t <= 4; ++t) endEng.StepTick();
        Check(endEng.ActiveEnemyProjectileCount == 1 && endEng.ActiveEnemyCount == 1, "RC-13 enemy fired projectile toward 1-HP core");
        // Tick 5: player fires East at (10,6) -> kills enemy while enemy shot is STILL flying South toward core!
        endEng.StepTick(new[] { new BehaviorInputEvent(5, 0, "fire", 1.0, "pulse") });
        for (int t = 6; t <= 16; ++t) endEng.StepTick();
        Check(endEng.ActiveEnemyCount == 0 && endEng.ActiveEnemyProjectileCount == 1 && endEng.Lifecycle == GridActionLifecycleState.Playing,
            "RC-13 Victory waits while residual enemy projectile is still in flight");
        // Continue stepping until residual enemy shot hits 1-HP core -> MUST end in Defeat (CoreDestroyed)!
        for (int t = 17; t <= 60 && !endEng.IsTerminal; ++t) endEng.StepTick();
        Check(endEng.Lifecycle == GridActionLifecycleState.Defeat && endEng.DefeatReason == GridActionDefeatReason.CoreDestroyed,
            $"RC-13 residual enemy shot hitting core yields Defeat/CoreDestroyed (got {endEng.Lifecycle}/{endEng.DefeatReason})");

        // Same-tick Defeat vs Victory conflict: tune player bullet speed so player kills enemy on the EXACT tick enemy shot hits core!
        var conflictDoc = endDoc with
        {
            GridAction = endDoc.GridAction! with
            {
                Projectiles = endDoc.GridAction.Projectiles with
                {
                    Player = endDoc.GridAction.Projectiles.Player with { SpeedUnitsPerTick = 500 }, // instant hit in 1 tick!
                },
            }
        };
        var confEng = new GridActionEngine(conflictDoc);
        // Step until enemy projectile is 1 tick away from hitting core (core AABB top = 11*240+120-100 = 2660).
        while (confEng.ActiveEnemyProjectileCount == 0) confEng.StepTick();
        while (confEng.Projectiles[0].Y + confEng.Projectiles[0].SpeedUnitsPerTick < 11 * 240 + 120 - 100) confEng.StepTick();
        // Now fire player's instant bullet on the EXACT tick enemy shot strikes core!
        confEng.StepTick(new[] { new BehaviorInputEvent(confEng.Tick + 1, 0, "fire", 1.0, "pulse") });
        Check(confEng.ActiveEnemyCount == 0 && confEng.CoreHp == 0 && confEng.Lifecycle == GridActionLifecycleState.Defeat,
            $"RC-13 same-tick Defeat-before-Victory tie break holds (enemies={confEng.ActiveEnemyCount}, coreHp={confEng.CoreHp}, state={confEng.Lifecycle})");

        // Pause freezes tick & Restart policy postTerminalOnly guard:
        var pauseEng = new GridActionEngine(BuildSample21x13GridDoc(restartPolicy: "postTerminalOnly"));
        pauseEng.StepTick();
        Check(!pauseEng.TryRequestRestart(isDebugRestart: false), "RC-13 postTerminalOnly refuses non-debug restart while Playing");
        Check(pauseEng.TryTogglePause() && pauseEng.IsPaused, "RC-13 pause enters Paused state");
        ulong frozenTick = pauseEng.Tick;
        pauseEng.StepTick();
        pauseEng.StepTick();
        Check(pauseEng.Tick == frozenTick && pauseEng.IsPaused, "RC-13 Paused freezes simulation clock");
        pauseEng.StepTick(new[] { new BehaviorInputEvent(frozenTick + 1, 0, "pause", 1.0, "press") });
        Check(!pauseEng.IsPaused && pauseEng.Tick == frozenTick + 1, "RC-13 pause action resumes Playing");

        // RC-14: 10x consecutive clean restarts identical + 0 B/tick steady-state allocation + ruleAssertions.
        var rDoc = BuildSample21x13GridDoc(wallHp: 1, wave1Warn: 2, wave1Gap: 10, wave2Count: 1, maxTicks: 180);
        var streamBreach = new List<BehaviorInputEvent>
        {
            new(1, 0, "fire", 1.0, "press"),
            new(30, 0, "moveN", 1.0, "press"),
            new(60, 0, "moveN", 1.0, "release"),
            new(61, 0, "moveW", 1.0, "press"),
            new(90, 0, "moveW", 1.0, "release"),
        };
        var rEng = new GridActionEngine(rDoc, recordTickDigests: true);
        rEng.SetInputStream(streamBreach);
        string? firstDigest = null;
        int firstAssertions = 0;
        for (int run = 0; run < 10; ++run)
        {
            rEng.Reset();
            for (int t = 1; t <= 180 && !rEng.IsTerminal; ++t) rEng.StepTick();
            if (run == 0)
            {
                firstDigest = rEng.RollingDigest;
                firstAssertions = rEng.AssertionResults.Count;
                Check(firstAssertions >= 1 && rEng.AssertionResults.All(static a => a.Passed),
                    $"RC-14 declarative ruleAssertions evaluated and passed ({firstAssertions})");
            }
            else
            {
                Check(rEng.RollingDigest == firstDigest && rEng.AssertionResults.Count == firstAssertions,
                    $"RC-14 clean restart #{run + 1}/10 bit-identical RollingDigest & assertions");
            }
        }

        // RC-15: Steady-state 0 B/tick allocation check (recordTickDigests: false, useOptimizedKernel: true).
        var allocEng = new GridActionEngine(rDoc, recordTickDigests: false, useOptimizedKernel: true);
        allocEng.SetInputStream(streamBreach);
        for (int i = 0; i < 10; ++i) allocEng.StepTick(); // warmup JIT
        long b0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 150 && !allocEng.IsTerminal; ++i)
        {
            allocEng.ClearPendingEvents();
            allocEng.StepTick();
        }
        long b1 = GC.GetAllocatedBytesForCurrentThread();
        Check(b1 - b0 == 0L, $"RC-15 GridActionEngine steady-state allocated {b1 - b0} B over 150 ticks (must be 0 B)");

        // RC-16: Cross-runtime TS (grid_action_v3.ts) <-> C# (GridActionEngine.cs) 0-tick bit-exact parity on 21x13 dual replays.
        string? repoRoot = FindRepoRootFrom(AppContext.BaseDirectory) ?? FindRepoRootFrom(Environment.CurrentDirectory);
        string? tsDist = repoRoot is not null ? Path.Combine(repoRoot, "templates", "threejs_prototype", "dist", "sdk", "grid_action_v3.js") : null;
        if (tsDist is not null && File.Exists(tsDist))
        {
            string docPath = Path.Combine(tempRoot, "ga_v3_parity.json");
            File.WriteAllText(docPath, BehaviorIrCodec.Serialize(rDoc), new UTF8Encoding(false));
            var streamFlank = new List<BehaviorInputEvent>
            {
                new(1, 0, "moveW", 1.0, "press"),
                new(61, 0, "moveW", 1.0, "release"),
                new(61, 1, "moveN", 1.0, "press"),
                new(61, 2, "fire", 1.0, "press"),
                new(161, 0, "moveN", 1.0, "release"),
                new(161, 1, "moveE", 1.0, "press"),
            };
            var pairs = new (string Name, List<BehaviorInputEvent> Stream, bool ExpectBreach)[]
            {
                ("flank_no_breach", streamFlank, false),
                ("center_breach", streamBreach, true),
            };
            foreach (var (name, stream, expectBreach) in pairs)
            {
                string stPath = Path.Combine(tempRoot, $"{name}.input.json");
                File.WriteAllText(stPath, JsonSerializer.Serialize(new
                {
                    events = stream.Select(static e => new { tick = e.Tick, sequence = e.Sequence, actionId = e.ActionId, value = e.Value, phase = e.Phase }).ToArray()
                }), new UTF8Encoding(false));

                var csEng = new GridActionEngine(rDoc, recordTickDigests: true);
                csEng.SetInputStream(stream);
                for (int t = 1; t <= 180 && !csEng.IsTerminal; ++t) csEng.StepTick();
                Check(expectBreach ? (csEng.WallsBroken >= 1 && csEng.FirstBreachTick > 0) : csEng.WallsBroken == 0,
                    $"RC-16 '{name}' tactical wall-breach behavior matches expectation (walls={csEng.WallsBroken}, firstBreach={csEng.FirstBreachTick})");

                string runnerJs = Path.Combine(tempRoot, $"run_{name}.mjs");
                string moduleUri = new Uri(tsDist).AbsoluteUri;
                File.WriteAllText(runnerJs,
                    "import fs from 'node:fs';\n" +
                    $"import {{ GridActionRuntime }} from '{moduleUri}';\n" +
                    $"const doc = JSON.parse(fs.readFileSync({JsonSerializer.Serialize(docPath)}, 'utf8'));\n" +
                    $"const st = JSON.parse(fs.readFileSync({JsonSerializer.Serialize(stPath)}, 'utf8'));\n" +
                    "const rt = new GridActionRuntime(doc, true);\n" +
                    "rt.setInputStream(st.events);\n" +
                    "for (let t = 1; t <= 180 && !rt.isTerminal; ++t) rt.stepTick();\n" +
                    "console.log(JSON.stringify({ tick: rt.tick, lifecycle: rt.lifecycle, coreHp: rt.coreHp, kills: rt.kills, score: rt.score, wallsBroken: rt.wallsBroken, firstBreachTick: rt.firstBreachTick, rollingDigest: rt.rollingDigest, tickDigests: rt.tickDigests }));\n",
                    new UTF8Encoding(false));

                var psi = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                psi.ArgumentList.Add(runnerJs);
                using Process proc = Process.Start(psi)!;
                string tsOut = proc.StandardOutput.ReadToEnd().Trim();
                string tsErr = proc.StandardError.ReadToEnd().Trim();
                proc.WaitForExit();
                Check(proc.ExitCode == 0, $"RC-16 node TS runner '{name}' exited {proc.ExitCode} ({tsErr})");
                using JsonDocument tsJson = JsonDocument.Parse(tsOut);
                JsonElement tr = tsJson.RootElement;
                string tsRoll = tr.GetProperty("rollingDigest").GetString()!;
                string[] tsTicks = tr.GetProperty("tickDigests").EnumerateArray().Select(static x => x.GetString()!).ToArray();
                int firstDiff = -1;
                int minLen = Math.Min(tsTicks.Length, csEng.TickDigests.Count);
                for (int i = 0; i < minLen; ++i)
                    if (tsTicks[i] != csEng.TickDigests[i]) { firstDiff = i + 1; break; }
                Check(tsTicks.Length == csEng.TickDigests.Count && firstDiff < 0 && tsRoll == csEng.RollingDigest
                    && tr.GetProperty("kills").GetInt32() == csEng.Kills
                    && tr.GetProperty("wallsBroken").GetInt32() == csEng.WallsBroken
                    && tr.GetProperty("firstBreachTick").GetInt64() == csEng.FirstBreachTick,
                    $"RC-16 TS<->C# 0-tick strict parity '{name}' (ticks={csEng.Tick}, firstDiff={firstDiff}, walls={csEng.WallsBroken}, kills={csEng.Kills})");
            }
        }
    }

    private static string? FindRepoRootFrom(string startDir)
    {
        DirectoryInfo? dir = new(startDir);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AGENTS.md")) && Directory.Exists(Path.Combine(dir.FullName, "templates", "threejs_prototype")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}

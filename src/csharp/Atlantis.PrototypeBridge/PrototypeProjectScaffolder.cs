using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Experiment.Authoring;
using Atlantis.Rules.Core;

namespace Atlantis.PrototypeBridge;

// Atomically validates a Three.js prototype bundle and scaffolds a runnable native Atlantis C# project with Launcher + GameLogic (Spec 0367 / Spec 0368 / Spec 0372).
public static class PrototypeProjectScaffolder
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static WorkspaceResult<PrototypeImportReport> ImportPrototype(PrototypeImportOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.PrototypeDir) || string.IsNullOrWhiteSpace(options.OutputProjectDir))
            return WorkspaceResult<PrototypeImportReport>.Fail("PB_INVALID_ARGS", "PrototypeDir and OutputProjectDir are required.");

        string protoDir = Path.GetFullPath(options.PrototypeDir);
        string outDir = Path.GetFullPath(options.OutputProjectDir);
        if (!Directory.Exists(protoDir))
            return WorkspaceResult<PrototypeImportReport>.Fail("PB_PROTOTYPE_NOT_FOUND", $"Prototype directory '{protoDir}' does not exist.");
        if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any() && !options.Overwrite)
            return WorkspaceResult<PrototypeImportReport>.Fail("PB_OUTPUT_EXISTS", $"Output directory '{outDir}' already exists and is non-empty (pass --overwrite to replace).");

        var manifestRes = PrototypeContractCodec.LoadManifest(Path.Combine(protoDir, "prototype.manifest.json"));
        if (!manifestRes.Ok) return WorkspaceResult<PrototypeImportReport>.Fail(manifestRes.Code, manifestRes.Message, manifestRes.FieldPath);
        PrototypeManifest m = manifestRes.Data!;

        // Resolve and validate schedule, protection, glTF, optional simulation entry, optional Behavior IR, optional workloads/inputStreams, and all golden traces before staging writes.
        string schedPath, protPath, goldenDir, gltfPath;
        string? simPath = null, behaviorIrPath = null, presentationPath = null, inputMapPath = null;
        var workloadSources = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var inputStreamSources = new SortedDictionary<string, string>(StringComparer.Ordinal);
        try
        {
            schedPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.Rules.SchedulePath, "rules.schedulePath");
            protPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.Rules.ProtectionPath, "rules.protectionPath");
            goldenDir = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.GoldenTraceDir, "goldenTraceDir");
            gltfPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.Scene.GltfPath, "scene.gltfPath");
            if (m.SimulationEntry is not null)
                simPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.SimulationEntry, "simulationEntry");
            if (m.BehaviorIrPath is not null)
                behaviorIrPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.BehaviorIrPath, "behaviorIr");
            if (m.PresentationPath is not null)
                presentationPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.PresentationPath, "presentation");
            if (m.InputMapPath is not null)
                inputMapPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.InputMapPath, "inputMap");
            if (m.Workloads is not null)
            {
                foreach (var kv in m.Workloads)
                    workloadSources[kv.Key] = PrototypeContractCodec.ResolveSafeChildPath(protoDir, kv.Value, $"workloads.{kv.Key}");
            }
            if (m.InputStreams is not null)
            {
                foreach (var kv in m.InputStreams)
                    inputStreamSources[kv.Key] = PrototypeContractCodec.ResolveSafeChildPath(protoDir, kv.Value, $"inputStreams.{kv.Key}");
            }
        }
        catch (ContractException ex)
        {
            return WorkspaceResult<PrototypeImportReport>.Fail(ex.Code, ex.Message, ex.FieldPath);
        }

        if (!File.Exists(schedPath)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_SCHEDULE_NOT_FOUND", $"Schedule file not found: '{m.Rules.SchedulePath}'.", "rules.schedulePath");
        if (!File.Exists(protPath)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_PROTECTION_NOT_FOUND", $"Protection file not found: '{m.Rules.ProtectionPath}'.", "rules.protectionPath");
        if (!File.Exists(gltfPath)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_GLTF_NOT_FOUND", $"glTF file not found: '{m.Scene.GltfPath}'.", "scene.gltfPath");
        if (simPath is not null && !File.Exists(simPath)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_SIM_NOT_FOUND", $"Simulation entry not found: '{m.SimulationEntry}'.", "simulationEntry");
        if (behaviorIrPath is not null && !File.Exists(behaviorIrPath)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_BEHAVIOR_IR_NOT_FOUND", $"Behavior IR file not found: '{m.BehaviorIrPath}'.", "behaviorIr");
        if (presentationPath is not null && !File.Exists(presentationPath)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_PRESENTATION_NOT_FOUND", $"Presentation file not found: '{m.PresentationPath}'.", "presentation");
        if (inputMapPath is not null && !File.Exists(inputMapPath)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_INPUT_MAP_NOT_FOUND", $"Input map file not found: '{m.InputMapPath}'.", "inputMap");
        foreach (var kv in workloadSources)
        {
            if (!File.Exists(kv.Value)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_WORKLOAD_NOT_FOUND", $"Workload schedule '{kv.Key}' not found.", $"workloads.{kv.Key}");
            try { _ = RuleDocumentCodec.LoadSchedule(kv.Value); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException)
            { return WorkspaceResult<PrototypeImportReport>.Fail("PB_INVALID_RULES", $"Workload '{kv.Key}': {ex.Message}", $"workloads.{kv.Key}"); }
        }
        foreach (var kv in inputStreamSources)
        {
            if (!File.Exists(kv.Value)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_INPUT_STREAM_NOT_FOUND", $"Input stream '{kv.Key}' not found.", $"inputStreams.{kv.Key}");
            try { _ = BehaviorIrEngine.LoadInputStream(kv.Value); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException)
            { return WorkspaceResult<PrototypeImportReport>.Fail("PB_INVALID_INPUT_STREAM", $"Input stream '{kv.Key}': {ex.Message}", $"inputStreams.{kv.Key}"); }
        }

        RuleScheduleDocument schedule;
        RuleProtectionDocument protection;
        try
        {
            schedule = RuleDocumentCodec.LoadSchedule(schedPath);
            protection = RuleDocumentCodec.LoadProtection(protPath);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException)
        {
            return WorkspaceResult<PrototypeImportReport>.Fail("PB_INVALID_RULES", ex.Message);
        }

        if (!string.Equals(protection.SceneGuid, m.Scene.EntrySceneGuid, StringComparison.OrdinalIgnoreCase))
            return WorkspaceResult<PrototypeImportReport>.Fail("PB_SCENE_GUID_MISMATCH",
                $"Manifest entrySceneGuid '{m.Scene.EntrySceneGuid}' disagrees with protection sceneGuid '{protection.SceneGuid}'.", "scene.entrySceneGuid");

        // Enforce complete 1:1 binding for every protected and writable entity declared in protection.json.
        var boundGuids = new HashSet<string>(m.EntityBindings.Select(static b => b.EntityGuid), StringComparer.OrdinalIgnoreCase);
        foreach (RuleProtectedEntity pe in protection.ProtectedEntities)
        {
            if (!boundGuids.Contains(pe.EntityGuid))
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_UNBOUND_PROTECTED",
                    $"Protected entity '{pe.Label}' ({pe.EntityGuid}) is missing from manifest entityBindings.", "entityBindings");
        }
        foreach (RuleWritableEntity we in protection.WritableEntities)
        {
            if (!boundGuids.Contains(we.EntityGuid))
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_UNBOUND_WRITABLE",
                    $"Writable entity '{we.Label}' ({we.EntityGuid}) is missing from manifest entityBindings.", "entityBindings");
        }

        BehaviorIrDocument? behaviorIr = null;
        string? irLfSha = null;
        if (behaviorIrPath is not null)
        {
            try
            {
                behaviorIr = BehaviorIrCodec.Load(behaviorIrPath);
                irLfSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(behaviorIrPath);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException)
            {
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_INVALID_BEHAVIOR_IR", ex.Message, "behaviorIr");
            }
            if (behaviorIr.TickRateHz != m.TickRateHz || behaviorIr.TotalTicks != m.TotalTicks)
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_BEHAVIOR_IR_MISMATCH",
                    $"Behavior IR timing ({behaviorIr.TickRateHz}Hz/{behaviorIr.TotalTicks}t) != manifest ({m.TickRateHz}Hz/{m.TotalTicks}t).", "behaviorIr");

            var irPolicySet = new HashSet<string>(behaviorIr.Policies.Keys, StringComparer.Ordinal);
            foreach (string policy in m.Policies)
            {
                if (!irPolicySet.Contains(policy))
                    return WorkspaceResult<PrototypeImportReport>.Fail("PB_BEHAVIOR_IR_POLICY",
                        $"Manifest policy '{policy}' is missing from Behavior IR policies.", "policies");
            }
            if (irPolicySet.Count != m.Policies.Count)
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_BEHAVIOR_IR_POLICY",
                    $"Behavior IR declares {irPolicySet.Count} policies but manifest declares {m.Policies.Count}.", "policies");

            foreach (string refGuid in EnumerateBehaviorEntityGuids(behaviorIr))
            {
                if (!boundGuids.Contains(refGuid))
                    return WorkspaceResult<PrototypeImportReport>.Fail("PB_UNBOUND_BEHAVIOR_ENTITY",
                        $"Behavior IR references entityGuid '{refGuid}' not bound in manifest entityBindings.", "behaviorIr");
            }
            if (behaviorIr.IsGridAction)
            {
                foreach (var kv in behaviorIr.Policies)
                {
                    if (string.Equals(kv.Value.Mode, "inputStream", StringComparison.Ordinal)
                        && (string.IsNullOrWhiteSpace(kv.Value.InputStream) || !inputStreamSources.ContainsKey(kv.Value.InputStream!)))
                    {
                        return WorkspaceResult<PrototypeImportReport>.Fail("PB_INPUT_STREAM_NOT_FOUND",
                            $"Behavior IR v3 policy '{kv.Key}' references undeclared inputStream '{kv.Value.InputStream}'.", "inputStreams");
                    }
                }
            }
            // Reject scaled actor HP/reward values that overflow shared Int32 bounds at import time (Spec 0384 R3 / M8).
            try
            {
                BehaviorIrEngine.ValidateScheduleActorBounds(behaviorIr, schedule);
                foreach (var kv in workloadSources)
                    BehaviorIrEngine.ValidateScheduleActorBounds(behaviorIr, RuleDocumentCodec.LoadSchedule(kv.Value));
            }
            catch (InvalidDataException ex)
            {
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_INVALID_BEHAVIOR_IR", ex.Message, "behaviorIr");
            }
        }

        string schedLfSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(schedPath);
        string protLfSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(protPath);
        string gltfLfSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(gltfPath);

        var goldenTraces = new List<(string Policy, string SourcePath)>(m.Policies.Count);
        foreach (string policy in m.Policies)
        {
            string tPath = Path.Combine(goldenDir, $"{policy}.trace.json");
            var tr = PrototypeContractCodec.LoadTrace(tPath);
            if (!tr.Ok) return WorkspaceResult<PrototypeImportReport>.Fail(tr.Code, $"Golden trace for policy '{policy}' invalid: {tr.Message}", tr.FieldPath);
            ParityTraceDocument td = tr.Data!;
            if (!string.Equals(td.PrototypeName, m.Name, StringComparison.Ordinal))
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_TRACE_MISMATCH", $"Trace '{policy}' prototypeName '{td.PrototypeName}' != '{m.Name}'.");
            if (!string.Equals(td.Policy, policy, StringComparison.Ordinal))
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_TRACE_MISMATCH", $"Trace '{policy}' policy '{td.Policy}' != '{policy}'.");
            if (td.TickRateHz != m.TickRateHz || td.TotalTicks != m.TotalTicks)
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_TRACE_MISMATCH", $"Trace '{policy}' timing ({td.TickRateHz}Hz/{td.TotalTicks}t) != manifest ({m.TickRateHz}Hz/{m.TotalTicks}t).");
            if (!string.Equals(td.ScheduleSha256, schedLfSha, StringComparison.OrdinalIgnoreCase))
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_TRACE_PROVENANCE", $"Trace '{policy}' scheduleSha256 does not match '{m.Rules.SchedulePath}'.");
            if (!string.Equals(td.ProtectionSha256, protLfSha, StringComparison.OrdinalIgnoreCase))
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_TRACE_PROVENANCE", $"Trace '{policy}' protectionSha256 does not match '{m.Rules.ProtectionPath}'.");
            if (!string.Equals(td.SceneSha256, gltfLfSha, StringComparison.OrdinalIgnoreCase))
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_TRACE_PROVENANCE", $"Trace '{policy}' sceneSha256 does not match '{m.Scene.GltfPath}'.");
            if (irLfSha is not null)
            {
                if (!string.Equals(td.BehaviorIrSha256, irLfSha, StringComparison.OrdinalIgnoreCase))
                    return WorkspaceResult<PrototypeImportReport>.Fail("PB_TRACE_PROVENANCE", $"Trace '{policy}' behaviorIrSha256 does not match '{m.BehaviorIrPath}'.");
                if (td.Checkpoints.Any(static c => string.IsNullOrEmpty(c.RollingDigest)))
                    return WorkspaceResult<PrototypeImportReport>.Fail("PB_TRACE_PROVENANCE", $"Path B trace '{policy}' is missing required per-tick rollingDigest on checkpoints.");
            }
            goldenTraces.Add((policy, tPath));
        }

        // Stage complete native Atlantis project into a sibling temp directory before crash-safe atomic commit (M7).
        string parentDir = Path.GetDirectoryName(outDir) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(parentDir);
        string stagingDir = Path.Combine(parentDir, $".{Path.GetFileName(outDir)}.staging_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        try
        {
            var sceneRes = PrototypeSceneIngestor.Ingest(protoDir, m, stagingDir, options.GltfImporterExe);
            if (!sceneRes.Ok) return WorkspaceResult<PrototypeImportReport>.Fail(sceneRes.Code, sceneRes.Message, sceneRes.FieldPath);
            IngestedSceneOutput sceneOut = sceneRes.Data!;

            // Copy validated rules, optional Behavior IR, and golden traces with canonical LF endings and no BOM.
            PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(stagingDir, "gameplay", "schedules", "baseline.schedule.json"), ReadTextNoBom(schedPath));
            PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(stagingDir, "gameplay", "protection", "baseline.protection.json"), ReadTextNoBom(protPath));
            if (behaviorIrPath is not null)
                PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(stagingDir, "gameplay", "behavior", "behavior_ir.json"), ReadTextNoBom(behaviorIrPath));
            if (presentationPath is not null)
                PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(stagingDir, "gameplay", "presentation", "presentation.json"), ReadTextNoBom(presentationPath));
            if (inputMapPath is not null)
                PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(stagingDir, "gameplay", "input", "input_map.json"), ReadTextNoBom(inputMapPath));
            var extraRuntimeFiles = new List<string>();
            foreach (var kv in workloadSources)
            {
                string rel = $"gameplay/schedules/{kv.Key}.schedule.json";
                PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(stagingDir, rel.Replace('/', Path.DirectorySeparatorChar)), ReadTextNoBom(kv.Value));
                extraRuntimeFiles.Add(rel);
            }
            foreach (var kv in inputStreamSources)
            {
                string rel = $"gameplay/inputs/{kv.Key}.input.json";
                PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(stagingDir, rel.Replace('/', Path.DirectorySeparatorChar)), ReadTextNoBom(kv.Value));
                extraRuntimeFiles.Add(rel);
            }

            IReadOnlyDictionary<string, (string? VfxRel, string? AudioRel)>? v3FeedbackAssets = null;
            if (behaviorIr is not null && behaviorIr.IsGridAction)
            {
                BehaviorIrV3Scaffolder.StagedFeedbackResult stagedFeedback;
                try
                {
                    stagedFeedback = BehaviorIrV3Scaffolder.StageFeedbackAssets(protoDir, stagingDir, behaviorIr);
                }
                catch (ContractException ex)
                {
                    return WorkspaceResult<PrototypeImportReport>.Fail(ex.Code, ex.Message, ex.FieldPath);
                }
                v3FeedbackAssets = stagedFeedback.EventAssetMap;
                foreach (string rel in stagedFeedback.StagedRelativePaths)
                    extraRuntimeFiles.Add(rel);
            }

            string dstGoldenDir = Path.Combine(stagingDir, "gameplay", "parity", "golden_traces");
            Directory.CreateDirectory(dstGoldenDir);
            foreach (var (policy, srcTrace) in goldenTraces)
                PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dstGoldenDir, $"{policy}.trace.json"), ReadTextNoBom(srcTrace));

            // Emit entity_map.json, import_record.json, atlantis.scene_components/1, atlantis.project.json, GameLogic, and runnable Exe Launcher.
            EmitEntityMap(stagingDir, m);
            string importRecordPath = EmitImportRecord(stagingDir, m, sceneOut, schedLfSha, protLfSha, irLfSha);
            string importRecordSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(importRecordPath);
            EmitSceneComponents(stagingDir, m, protection, behaviorIr);
            string projPath = EmitProjectJson(stagingDir, m, sceneOut.EntrySceneRelativePath, behaviorIr is not null, presentationPath is not null, inputMapPath is not null, extraRuntimeFiles);
            EmitGameLogicScaffold(stagingDir, m, sceneOut.EntrySceneRelativePath, behaviorIr, v3FeedbackAssets);
            EmitLauncherScaffold(stagingDir, m, sceneOut.EntrySceneRelativePath, behaviorIr, presentationPath is not null, inputMapPath is not null, extraRuntimeFiles);

            // Preserve Path A user-owned src/GameLogic/*.cs outside Generated/ on --overwrite unless --reset-custom-code (Spec 0373 R3 / R12).
            if (options.Overwrite && options.PreserveCustomCode && behaviorIr is null)
                PreservePathACustomCode(outDir, stagingDir);

            string projSha = PrototypeContractCodec.Sha256File(projPath);
            var commitRes = CommitStagingDirectory(stagingDir, outDir, options.Overwrite);
            if (!commitRes.Ok) return WorkspaceResult<PrototypeImportReport>.Fail(commitRes.Code, commitRes.Message, commitRes.FieldPath);

            return WorkspaceResult<PrototypeImportReport>.Success(new PrototypeImportReport(
                PrototypeImportReport.SchemaId,
                m.Name,
                outDir,
                m.Scene.EntrySceneGuid,
                sceneOut.EntrySceneRelativePath,
                sceneOut.MeshCount,
                sceneOut.MaterialCount,
                sceneOut.NodeCount,
                m.EntityBindings.Count,
                m.Policies,
                sceneOut.UsedNativeGltfImporter,
                projSha,
                sceneOut.SceneSha256,
                schedLfSha,
                protLfSha,
                irLfSha,
                behaviorIr?.TriggerZones.Count ?? 0,
                importRecordSha));
        }
        finally
        {
            if (Directory.Exists(stagingDir))
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    // Commits staged output atomically: never deletes non-overwrite targets; overwrites via sibling backup-swap with rollback (M7).
    internal static WorkspaceResult<bool> CommitStagingDirectory(string stagingDir, string outDir, bool overwrite)
    {
        if (!overwrite)
        {
            if (Directory.Exists(outDir))
            {
                if (Directory.EnumerateFileSystemEntries(outDir).Any())
                    return WorkspaceResult<bool>.Fail("PB_OUTPUT_EXISTS", $"Output directory '{outDir}' already exists and is non-empty (pass --overwrite to replace).");
                // Empty pre-created directory: remove only if still empty (Directory.Delete(outDir, false) fails atomically if non-empty).
                try { Directory.Delete(outDir, recursive: false); }
                catch (IOException) { return WorkspaceResult<bool>.Fail("PB_OUTPUT_EXISTS", $"Output directory '{outDir}' became non-empty concurrently."); }
            }
            try
            {
                Directory.Move(stagingDir, outDir);
                return WorkspaceResult<bool>.Success(true);
            }
            catch (IOException ex)
            {
                return WorkspaceResult<bool>.Fail("PB_OUTPUT_EXISTS", $"Unable to commit '{outDir}' without --overwrite: {ex.Message}");
            }
        }

        string parentDir = Path.GetDirectoryName(outDir) ?? Directory.GetCurrentDirectory();
        string? backupDir = null;
        if (Directory.Exists(outDir))
        {
            backupDir = Path.Combine(parentDir, $".{Path.GetFileName(outDir)}.backup_{Guid.NewGuid():N}");
            Directory.Move(outDir, backupDir);
        }
        try
        {
            Directory.Move(stagingDir, outDir);
        }
        catch (Exception ex)
        {
            if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(outDir))
                try { Directory.Move(backupDir, outDir); } catch { }
            return WorkspaceResult<bool>.Fail("PB_COMMIT_FAILED", $"Atomic overwrite failed and previous output was restored: {ex.Message}");
        }
        if (backupDir is not null && Directory.Exists(backupDir))
            try { Directory.Delete(backupDir, recursive: true); } catch { }
        return WorkspaceResult<bool>.Success(true);
    }

    private static string ReadTextNoBom(string path)
    {
        string text = File.ReadAllText(path, Encoding.UTF8);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    private static IEnumerable<string> EnumerateBehaviorEntityGuids(BehaviorIrDocument ir)
    {
        foreach (BehaviorEmitterRule e in ir.Emitters) yield return e.EntityGuid;
        foreach (BehaviorActionRule a in ir.Actions) yield return a.EntityGuid;
        foreach (BehaviorTriggerZone tz in ir.TriggerZones) yield return tz.EntityGuid;
        foreach (BehaviorObservedEntity o in ir.ObservedEntities) yield return o.EntityGuid;
        if (ir.IsGridAction && ir.GridAction is not null)
        {
            GridLayoutDef g = ir.GridAction.Grid;
            foreach (GridDestructibleWallDef w in g.DestructibleWalls)
                if (!string.IsNullOrWhiteSpace(w.EntityGuid)) yield return w.EntityGuid!;
            if (!string.IsNullOrWhiteSpace(g.Core.EntityGuid)) yield return g.Core.EntityGuid!;
            if (!string.IsNullOrWhiteSpace(g.Core.BeaconEntityGuid)) yield return g.Core.BeaconEntityGuid!;
            foreach (GridEntryDef en in g.Entries)
                if (!string.IsNullOrWhiteSpace(en.WarningEntityGuid)) yield return en.WarningEntityGuid!;
        }
    }

    private static void EmitEntityMap(string stagingDir, PrototypeManifest m)
    {
        object doc = m.BehaviorIrPath is null
            ? new
            {
                schema = "atlantis.prototype_entity_map/1",
                prototypeName = m.Name,
                sceneGuid = m.Scene.EntrySceneGuid,
                simulationEntry = m.SimulationEntry,
                bindings = m.EntityBindings.OrderBy(static b => b.NodeName, StringComparer.Ordinal).ToArray(),
            }
            : new
            {
                schema = "atlantis.prototype_entity_map/1",
                prototypeName = m.Name,
                sceneGuid = m.Scene.EntrySceneGuid,
                simulationEntry = m.SimulationEntry,
                behaviorIr = "gameplay/behavior/behavior_ir.json",
                bindings = m.EntityBindings.OrderBy(static b => b.NodeName, StringComparer.Ordinal).ToArray(),
            };
        PrototypeSceneIngestor.WriteUtf8Lf(
            Path.Combine(stagingDir, "gameplay", "parity", "entity_map.json"),
            JsonSerializer.Serialize(doc, IndentedJson) + "\n");
    }

    private static void EmitSceneComponents(string stagingDir, PrototypeManifest m, RuleProtectionDocument prot, BehaviorIrDocument? behaviorIr)
    {
        // Group components by canonical entityGuid so TriggerBox entries merge cleanly with anchor/node configs (PascalCase field names preserved).
        var byEntity = new SortedDictionary<string, List<object>>(StringComparer.Ordinal);
        List<object> Bucket(string guid)
        {
            if (!byEntity.TryGetValue(guid, out List<object>? list))
            {
                list = new List<object>();
                byEntity[guid] = list;
            }
            return list;
        }

        int pIdx = 0;
        foreach (RuleProtectedEntity pe in prot.ProtectedEntities.OrderBy(static x => x.EntityGuid, StringComparer.Ordinal))
        {
            Bucket(pe.EntityGuid).Add(new
            {
                type = $"{m.Name}.GameLogic.ProtectedAnchorConfig",
                fields = new Dictionary<string, object>(StringComparer.Ordinal) { ["SlotIndex"] = pIdx++ },
            });
        }
        int wIdx = 0;
        foreach (RuleWritableEntity we in prot.WritableEntities.OrderBy(static x => x.EntityGuid, StringComparer.Ordinal))
        {
            Bucket(we.EntityGuid).Add(new
            {
                type = $"{m.Name}.GameLogic.WritableNodeConfig",
                fields = new Dictionary<string, object>(StringComparer.Ordinal) { ["SlotIndex"] = wIdx++ },
            });
        }
        if (behaviorIr is not null)
        {
            foreach (BehaviorTriggerZone tz in behaviorIr.TriggerZones.OrderBy(static x => x.EntityGuid, StringComparer.Ordinal))
            {
                Bucket(tz.EntityGuid).Add(new
                {
                    type = "Atlantis.Engine.TriggerBox",
                    fields = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["Enabled"] = 1,
                        ["InheritRotation"] = behaviorIr.Version >= 2 ? 1 : 0,
                        ["InheritScale"] = behaviorIr.Version >= 2 ? 1 : 0,
                        ["LayerMask"] = tz.LayerMask,
                        ["LocalCenter"] = tz.LocalCenter,
                        ["LocalHalfExtents"] = tz.LocalHalfExtents,
                        ["TagId"] = tz.TagId,
                    },
                });
            }
        }

        var entities = byEntity.Select(static kv => new { entity = kv.Key, components = kv.Value.ToArray() }).ToArray();
        var doc = new { schema = "atlantis.scene_components/1", scene = m.Scene.EntrySceneGuid, entities };
        PrototypeSceneIngestor.WriteUtf8Lf(
            Path.Combine(stagingDir, "gameplay", "scenes", $"{m.Scene.EntrySceneGuid}.components.json"),
            JsonSerializer.Serialize(doc, IndentedJson) + "\n");
    }

    private static string EmitImportRecord(
        string stagingDir,
        PrototypeManifest m,
        IngestedSceneOutput sceneOut,
        string schedSha,
        string protSha,
        string? irSha)
    {
        var doc = new
        {
            schema = "atlantis.prototype_import_record/1",
            prototypeName = m.Name,
            entrySceneGuid = m.Scene.EntrySceneGuid,
            entryScene = sceneOut.EntrySceneRelativePath,
            manifestSha256 = m.SourceSha256,
            sceneSha256 = sceneOut.SceneSha256,
            scheduleSha256 = schedSha,
            protectionSha256 = protSha,
            behaviorIrSha256 = irSha,
            policies = m.Policies.OrderBy(static p => p, StringComparer.Ordinal).ToArray(),
            importedMeshCount = sceneOut.MeshCount,
            importedMaterialCount = sceneOut.MaterialCount,
            importedNodeCount = sceneOut.NodeCount,
        };
        string path = Path.Combine(stagingDir, "gameplay", "parity", "import_record.json");
        PrototypeSceneIngestor.WriteUtf8Lf(path, JsonSerializer.Serialize(doc, IndentedJson) + "\n");
        return path;
    }

    private static void PreservePathACustomCode(string existingOutDir, string stagingDir)
    {
        string srcLogic = Path.Combine(existingOutDir, "src", "GameLogic");
        string dstLogic = Path.Combine(stagingDir, "src", "GameLogic");
        if (!Directory.Exists(srcLogic)) return;
        foreach (string file in Directory.GetFiles(srcLogic, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcLogic, file).Replace('\\', '/');
            if (rel.StartsWith("Generated/", StringComparison.OrdinalIgnoreCase)
                || rel.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
                || rel.StartsWith("obj/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string dstPath = Path.Combine(dstLogic, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dstPath)!);
            File.Copy(file, dstPath, overwrite: true);
        }
    }

    private static string EmitProjectJson(
        string stagingDir, PrototypeManifest m, string entrySceneRel, bool useBehaviorIr, bool hasPresentation, bool hasInputMap, IReadOnlyList<string> extraRuntimeFiles)
    {
        var runtimeData = new List<string>
        {
            entrySceneRel,
            "gameplay/parity/entity_map.json",
            "gameplay/parity/import_record.json",
            "gameplay/protection/baseline.protection.json",
            "gameplay/schedules/baseline.schedule.json",
        };
        if (useBehaviorIr) runtimeData.Add("gameplay/behavior/behavior_ir.json");
        if (hasPresentation) runtimeData.Add("gameplay/presentation/presentation.json");
        if (hasInputMap) runtimeData.Add("gameplay/input/input_map.json");
        foreach (string rel in extraRuntimeFiles)
        {
            if (!runtimeData.Contains(rel, StringComparer.Ordinal)) runtimeData.Add(rel);
        }
        runtimeData.Sort(StringComparer.Ordinal);

        var doc = new
        {
            schemaVersion = 1,
            name = m.Name,
            engineVersion = "0.1.0",
            entryScene = entrySceneRel,
            entrySceneGuid = m.Scene.EntrySceneGuid,
            assetsRoot = "assets",
            catalogSource = "assets/asset_catalog.txt",
            cookedDir = ".atlantis/cooked",
            gameplay = new
            {
                launcherProject = $"src/Launcher/{m.Name}.Launcher.csproj",
                logicProject = $"src/GameLogic/{m.Name}.GameLogic.csproj",
                logicAssembly = $"{m.Name}.GameLogic",
            },
            runtimeData = runtimeData.ToArray(),
        };
        string path = Path.Combine(stagingDir, "atlantis.project.json");
        PrototypeSceneIngestor.WriteUtf8Lf(path, JsonSerializer.Serialize(doc, IndentedJson) + "\n");
        return path;
    }

    private static void EmitGameLogicScaffold(
        string stagingDir,
        PrototypeManifest m,
        string entrySceneRel,
        BehaviorIrDocument? behaviorIr,
        IReadOnlyDictionary<string, (string? VfxRel, string? AudioRel)>? v3FeedbackAssets = null)
    {
        string dir = Path.Combine(stagingDir, "src", "GameLogic");
        Directory.CreateDirectory(dir);
        bool useBehaviorIr = behaviorIr is not null;

        // Generated GameLogic.csproj references runtime-safe assemblies only (zero *.Authoring / Atlantis.PrototypeBridge).
        string csproj = $"""
<Project Sdk="Microsoft.NET.Sdk">

  <Import Project="$(ATLANTIS_SDK_ROOT)/sdk/dotnet/Atlantis.Sdk.props"
          Condition="'$(ATLANTIS_SDK_ROOT)' != '' And Exists('$(ATLANTIS_SDK_ROOT)/sdk/dotnet/Atlantis.Sdk.props')" />

  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Library</OutputType>
    <AssemblyName>{m.Name}.GameLogic</AssemblyName>
    <RootNamespace>{m.Name}.GameLogic</RootNamespace>
    <AllowUnsafeBlocks>false</AllowUnsafeBlocks>
    <GenerateDocumentationFile>false</GenerateDocumentationFile>
  </PropertyGroup>

  <ItemGroup Condition="'$(ATLANTIS_SDK_ROOT)' == '' Or !Exists('$(ATLANTIS_SDK_ROOT)/sdk/dotnet/Atlantis.Sdk.props')">
    <ProjectReference Include="../../../../../src/csharp/Atlantis.Gameplay/Atlantis.Gameplay.csproj" />
    <ProjectReference Include="../../../../../src/csharp/Atlantis.Engine/Atlantis.Engine.csproj" />
    <ProjectReference Include="../../../../../src/csharp/Atlantis.Rules.Core/Atlantis.Rules.Core.csproj" />
    <ProjectReference Include="../../../../../src/csharp/Atlantis.Engine.Generators/Atlantis.Engine.Generators.csproj"
                      OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
  </ItemGroup>

</Project>
""";
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}.GameLogic.csproj"), csproj + "\n");

        if (useBehaviorIr)
        {
            string simCs = behaviorIr!.IsGridAction
                ? BehaviorIrV3Scaffolder.BuildSimulationCs(m, entrySceneRel)
                : BuildBehaviorIrSimulationCs(m, entrySceneRel, behaviorIr!);
            string modCs = behaviorIr!.IsGridAction
                ? BehaviorIrV3Scaffolder.BuildModuleCs(m, behaviorIr!, v3FeedbackAssets ?? new Dictionary<string, (string?, string?)>(StringComparer.Ordinal))
                : BuildBehaviorIrModuleCs(m, behaviorIr!);
            PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}Simulation.cs"), simCs + "\n");
            PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}Module.cs"), modCs + "\n");
        }
        else
        {
            string genDir = Path.Combine(dir, "Generated");
            Directory.CreateDirectory(genDir);
            PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(genDir, $"{m.Name}Generated.cs"), BuildPathAGeneratedCs(m, entrySceneRel) + "\n");
            PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}Simulation.cs"), BuildPathASimulationScaffoldCs(m, entrySceneRel) + "\n");
            PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}Module.cs"), BuildPathAModuleCs(m) + "\n");
        }
    }

    // Generates a runnable standalone Exe Launcher wired to GameLogic and staging required gameplay/scene files (Spec 0372 / Spec 0375 / Spec 0376).
    private static void EmitLauncherScaffold(
        string stagingDir, PrototypeManifest m, string entrySceneRel, BehaviorIrDocument? behaviorIr, bool hasPresentation, bool hasInputMap, IReadOnlyList<string> extraRuntimeFiles)
    {
        string dir = Path.Combine(stagingDir, "src", "Launcher");
        Directory.CreateDirectory(dir);
        bool useBehaviorIr = behaviorIr is not null;

        var extraItems = new List<string>(3 + extraRuntimeFiles.Count);
        if (useBehaviorIr)
            extraItems.Add("    <Content Include=\"../../gameplay/behavior/behavior_ir.json\"\n             Link=\"gameplay/behavior/behavior_ir.json\"\n             CopyToOutputDirectory=\"Always\"\n             CopyToPublishDirectory=\"Always\" />");
        if (hasPresentation)
            extraItems.Add("    <Content Include=\"../../gameplay/presentation/presentation.json\"\n             Link=\"gameplay/presentation/presentation.json\"\n             CopyToOutputDirectory=\"Always\"\n             CopyToPublishDirectory=\"Always\" />");
        if (hasInputMap)
            extraItems.Add("    <Content Include=\"../../gameplay/input/input_map.json\"\n             Link=\"gameplay/input/input_map.json\"\n             CopyToOutputDirectory=\"Always\"\n             CopyToPublishDirectory=\"Always\" />");
        foreach (string rel in extraRuntimeFiles)
            extraItems.Add($"    <Content Include=\"../../{rel}\"\n             Link=\"{rel}\"\n             CopyToOutputDirectory=\"Always\"\n             CopyToPublishDirectory=\"Always\" />");
        string behaviorContentItem = extraItems.Count > 0 ? string.Join("\n", extraItems) : string.Empty;

        string csproj = $"""
<Project Sdk="Microsoft.NET.Sdk">

  <Import Project="$(ATLANTIS_SDK_ROOT)/sdk/dotnet/Atlantis.Sdk.props"
          Condition="'$(ATLANTIS_SDK_ROOT)' != '' And Exists('$(ATLANTIS_SDK_ROOT)/sdk/dotnet/Atlantis.Sdk.props')" />

  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <AssemblyName>{m.Name}</AssemblyName>
    <RootNamespace>{m.Name}.Launcher</RootNamespace>
    <AllowUnsafeBlocks>false</AllowUnsafeBlocks>
    <GenerateDocumentationFile>false</GenerateDocumentationFile>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="../GameLogic/{m.Name}.GameLogic.csproj" />
    <Content Include="../../atlantis.project.json"
             Link="atlantis.project.json"
             CopyToOutputDirectory="Always"
             CopyToPublishDirectory="Always" />
    <Content Include="../../gameplay/schedules/baseline.schedule.json"
             Link="gameplay/schedules/baseline.schedule.json"
             CopyToOutputDirectory="Always"
             CopyToPublishDirectory="Always" />
    <Content Include="../../gameplay/protection/baseline.protection.json"
             Link="gameplay/protection/baseline.protection.json"
             CopyToOutputDirectory="Always"
             CopyToPublishDirectory="Always" />
    <Content Include="../../gameplay/parity/entity_map.json"
             Link="gameplay/parity/entity_map.json"
             CopyToOutputDirectory="Always"
             CopyToPublishDirectory="Always" />
    <Content Include="../../gameplay/parity/import_record.json"
             Link="gameplay/parity/import_record.json"
             CopyToOutputDirectory="Always"
             CopyToPublishDirectory="Always" />
    <Content Include="../../{entrySceneRel}"
             Link="{entrySceneRel}"
             CopyToOutputDirectory="Always"
             CopyToPublishDirectory="Always" />
{behaviorContentItem}  </ItemGroup>

  <ItemGroup Condition="'$(ATLANTIS_SDK_ROOT)' == '' Or !Exists('$(ATLANTIS_SDK_ROOT)/sdk/dotnet/Atlantis.Sdk.props')">
    <ProjectReference Include="../../../../../src/csharp/Atlantis.Gameplay/Atlantis.Gameplay.csproj" />
    <ProjectReference Include="../../../../../src/csharp/Atlantis.Engine/Atlantis.Engine.csproj" />
    <ProjectReference Include="../../../../../src/csharp/Atlantis.Rules.Core/Atlantis.Rules.Core.csproj" />
  </ItemGroup>

</Project>
""";
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}.Launcher.csproj"), csproj + "\n");

        string programCs = !useBehaviorIr
            ? BuildPathALauncherProgramCs(m, entrySceneRel)
            : (behaviorIr!.IsGridAction
                ? BehaviorIrV3Scaffolder.BuildLauncherProgramCs(m, entrySceneRel)
                : (behaviorIr!.Version >= 2 ? BuildBehaviorIrV2LauncherProgramCs(m, entrySceneRel) : BuildBehaviorIrLauncherProgramCs(m, entrySceneRel)));
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, "Program.cs"), programCs + "\n");
    }

    private static string BuildBehaviorIrSimulationCs(PrototypeManifest m, string entrySceneRel, BehaviorIrDocument ir)
    {
        string createSig = ir.Version >= 2
            ? "public static BehaviorIrEngine CreateEngine(string projectDir, string policy, bool interactiveMode = false, string? scheduleOverridePath = null, bool recordTickDigests = true, bool? useOptimizedKernel = null)"
            : "public static BehaviorIrEngine CreateEngine(string projectDir, string policy, bool interactiveMode = false)";
        string schedExpr = ir.Version >= 2
            ? "string schedPath = string.IsNullOrWhiteSpace(scheduleOverridePath) ? Path.Combine(projectDir, \"gameplay\", \"schedules\", \"baseline.schedule.json\") : Path.GetFullPath(scheduleOverridePath);\n        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(schedPath);"
            : "RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(projectDir, \"gameplay\", \"schedules\", \"baseline.schedule.json\"));";
        string loadBlock = ir.Version >= 2
            ? "        var (worldPos, worldMats) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(\n" +
              "            Path.Combine(projectDir, EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)));\n" +
              "        bool effectiveO1 = useOptimizedKernel ?? BehaviorIrEngine.ReadO1OptimizedKernelFromProject(projectDir, defaultValue: false);\n" +
              "        return new BehaviorIrEngine(ir, sched, worldPos, policy, interactiveMode, worldMats, useOptimizedKernel: effectiveO1, recordTickDigests: recordTickDigests);\n"
            : "        Dictionary<string, double[]> worldPos = BehaviorIrEngine.LoadWorldPositionsFromSceneTxt(\n" +
              "            Path.Combine(projectDir, EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)));\n" +
              "        return new BehaviorIrEngine(ir, sched, worldPos, policy, interactiveMode);\n";
        return $$"""
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Atlantis.Rules.Core;

namespace {{m.Name}}.GameLogic;

// Zero-translation simulation delegating directly through {{m.Name}}Module so host and parity paths share one executor (Spec 0368 / Spec 0372).
public static class {{m.Name}}Simulation
{
    public const string PrototypeName = "{{m.Name}}";
    public const int TickRateHz = {{m.TickRateHz}};
    public const ulong TotalTicks = {{m.TotalTicks}}UL;
    public const ulong DefaultSeed = BehaviorIrEngine.DefaultSeed;
    public const string EntrySceneRelativePath = "{{entrySceneRel}}";
    public const string BehaviorIrRelativePath = "gameplay/behavior/behavior_ir.json";

    public static BehaviorIrRunSummary RunPolicyAndWriteTrace(
        string projectDir,
        string policy,
        string traceOutPath,
        ulong seed = DefaultSeed)
    {
        var mod = new {{m.Name}}Module(projectDir, policy, traceOutPath, seed);
        mod.RunHeadlessToCompletion();
        return mod.LastSummary ?? throw new InvalidDataException("Module finished without producing a run summary.");
    }

    public static IReadOnlyList<BehaviorIrRunSummary> RunAllPoliciesAndWriteTraces(
        string projectDir,
        string outDir,
        ulong seed = DefaultSeed)
    {
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(projectDir, BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var summaries = new List<BehaviorIrRunSummary>(ir.Policies.Count);
        foreach (string policy in ir.Policies.Keys.OrderBy(static k => k, System.StringComparer.Ordinal))
            summaries.Add(RunPolicyAndWriteTrace(projectDir, policy, Path.Combine(outDir, $"{policy}.trace.json"), seed));
        return summaries;
    }

    {{createSig}}
    {
        {{schedExpr}}
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(projectDir, BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar)));
{{loadBlock}}    }
}
""";
    }

    private static string MapKeyHintToKeyCode(string? keyHint) => BehaviorIrV3Scaffolder.MapKeyHintToKeyCode(keyHint);

    private static string BuildBehaviorIrModuleCs(PrototypeManifest m, BehaviorIrDocument ir)
    {
        if (ir.Version >= 2) return BuildBehaviorIrV2ModuleCs(m, ir);
        var bindLines = new StringBuilder();
        if (ir.InputBindings is { Count: > 0 })
        {
            foreach (BehaviorInputBinding ib in ir.InputBindings)
            {
                string keys = string.Join(", ", ib.KeyHints.Select(MapKeyHintToKeyCode));
                bindLines.Append("        map.BindAction(\"").Append(ib.ActionId).Append("\", ").Append(keys).Append(");\n");
            }
        }
        else
        {
            foreach (BehaviorActionRule a in ir.Actions)
                bindLines.Append("        map.BindAction(\"").Append(a.Id).Append("\", ").Append(MapKeyHintToKeyCode(a.KeyHint)).Append(");\n");
        }
        string defaultPolicy = ir.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal).FirstOrDefault() ?? "NoOp";

        return $$"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;

namespace {{m.Name}}.GameLogic;

[AtlantisComponent]
public partial struct ProtectedAnchorConfig
{
    public int SlotIndex;
}

[AtlantisComponent]
public partial struct WritableNodeConfig
{
    public int SlotIndex;
}

// Native Atlantis IGameModule driving BehaviorIrEngine with live GameHost input, HUD, visual feedback & parity trace capture (Spec 0372 / Spec 0373).
public sealed class {{m.Name}}Module : IGameModule
{
    private readonly string? _configuredProjectRoot;
    private readonly string _policy;
    private readonly string? _traceOutPath;
    private readonly ulong _seed;
    private readonly string _executionSource;
    private readonly bool _exitOnComplete;
    private readonly bool _interactiveMode;
    private readonly Queue<string> _pendingActions = new();
    private readonly List<BehaviorIrCheckpoint> _checkpoints = new(8);
    private readonly Dictionary<ulong, string> _captureRequests;
    private readonly Dictionary<EntityGuid, TransformData> _baseTransforms = new();
    private string? _resolvedProjectRoot;
    private BehaviorIrEngine? _engine;
    private bool _traceWritten;
    private int _updateCalls;

    public BehaviorIrEngine? Engine => _engine;
    public ulong Tick => _engine?.Tick ?? 0UL;
    public IReadOnlyDictionary<string, long>? Variables => _engine?.Variables;
    public BehaviorIrRunSummary? LastSummary { get; private set; }

    public {{m.Name}}Module()
        : this(null, "{{defaultPolicy}}", null, BehaviorIrEngine.DefaultSeed, OperatingSystem.IsAndroid() ? "android_activity" : "gamehost_windowed", false, null)
    {
    }

    public {{m.Name}}Module(
        string? projectRoot,
        string policy = "{{defaultPolicy}}",
        string? traceOutPath = null,
        ulong seed = BehaviorIrEngine.DefaultSeed,
        string executionSource = "offline_module",
        bool exitOnComplete = false,
        IReadOnlyDictionary<ulong, string>? captureRequests = null)
    {
        _configuredProjectRoot = projectRoot;
        _policy = policy;
        _traceOutPath = traceOutPath;
        _seed = seed;
        _executionSource = executionSource;
        _exitOnComplete = exitOnComplete;
        _interactiveMode = string.Equals(policy, "Interactive", StringComparison.OrdinalIgnoreCase);
        _captureRequests = captureRequests is not null ? new Dictionary<ulong, string>(captureRequests) : new Dictionary<ulong, string>();
    }

    // Standard hook discovered by AtlantisGameActivity and Launcher to bind Behavior IR action keys automatically (Spec 0373 R2).
    public static InputActionMap CreateDefaultInputActions()
    {
        var map = new InputActionMap();
{{bindLines}}        return map;
    }

    public void EnqueueAction(string actionId)
    {
        if (!string.IsNullOrWhiteSpace(actionId)) _pendingActions.Enqueue(actionId);
    }

    public void OnStart(IGameContext ctx)
    {
        _checkpoints.Clear();
        _pendingActions.Clear();
        _baseTransforms.Clear();
        _traceWritten = false;
        _updateCalls = 0;
        LastSummary = null;

        string root = ResolveProjectRoot(_configuredProjectRoot);
        _resolvedProjectRoot = root;
        _engine = {{m.Name}}Simulation.CreateEngine(root, _policy, _interactiveMode);

        if (ctx is not null)
        {
            foreach (BehaviorActionRule act in _engine.Document.Actions)
            {
                if (EntityGuid.TryParse(act.EntityGuid, out EntityGuid guid) && ctx.World.Exists(guid))
                    _baseTransforms[guid] = ctx.World.GetTransform(guid);
            }
            foreach (BehaviorObservedEntity obs in _engine.Document.ObservedEntities)
            {
                if (EntityGuid.TryParse(obs.EntityGuid, out EntityGuid guid) && !_baseTransforms.ContainsKey(guid) && ctx.World.Exists(guid))
                    _baseTransforms[guid] = ctx.World.GetTransform(guid);
            }
        }
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_engine is null)
            throw new InvalidOperationException("{{m.Name}}Module.OnFixedTick called before OnStart.");
        if (_engine.Tick >= _engine.Document.TotalTicks) return;

        string? manualAction = _pendingActions.Count > 0 ? _pendingActions.Dequeue() : null;
        if (manualAction is null && _interactiveMode && context is not null)
        {
            foreach (BehaviorActionRule act in _engine.Document.Actions)
            {
                if (context.Actions.WasActionJustPressed(act.Id))
                {
                    manualAction = act.Id;
                    break;
                }
            }
        }

        _engine.StepTick(manualAction);

        ulong t = _engine.Tick;
        if (t % _engine.Document.CheckpointIntervalTicks == 0UL || t == _engine.Document.TotalTicks)
            _checkpoints.Add(_engine.CaptureCheckpoint());

        if (context is not null)
            SyncVisualFeedback(context);

        if (t == _engine.Document.TotalTicks)
            FinalizeSummaryAndTrace();
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
        if (_engine is null || context is null) return;
        _updateCalls++;
        DrawLiveHud(context);

        // Capture requested frames after at least one RunFrame has presented so the PNG reflects the updated tick (Spec 0373 R2).
        if (_updateCalls > 1 && _captureRequests.Count > 0)
        {
            List<ulong>? done = null;
            foreach (var kv in _captureRequests)
            {
                if (_engine.Tick < kv.Key) continue;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(kv.Value));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                context.Diagnostics.CaptureFramePng(kv.Value);
                (done ??= new List<ulong>()).Add(kv.Key);
            }
            if (done is not null)
            {
                foreach (ulong k in done) _captureRequests.Remove(k);
            }
        }

        if (_exitOnComplete && _engine.Tick >= _engine.Document.TotalTicks && _captureRequests.Count == 0 && _updateCalls > 1)
            context.RequestExit();
    }

    public void OnShutdown(IGameContext context)
    {
        if (_engine is not null && LastSummary is null)
            FinalizeSummaryAndTrace();
        _pendingActions.Clear();
        _baseTransforms.Clear();
        _engine = null;
    }

    // Runs the full fixed-step lifecycle (OnStart -> TotalTicks x OnFixedTick -> OnShutdown) offline without a GPU host.
    public void RunHeadlessToCompletion()
    {
        OnStart(null!);
        float fixedDt = 1.0f / {{m.Name}}Simulation.TickRateHz;
        ulong total = _engine!.Document.TotalTicks;
        for (ulong i = 0UL; i < total; ++i)
            OnFixedTick(null!, fixedDt);
        OnShutdown(null!);
    }

    private void SyncVisualFeedback(IGameContext context)
    {
        if (_engine is null || _baseTransforms.Count == 0) return;
        int activeActors = 0;
        for (int i = 0; i < _engine.Actors.Count; ++i)
            if (_engine.Actors[i].Active) activeActors++;
        float pulse = activeActors > 0 ? 0.15f * MathF.Sin((float)_engine.Tick * 0.25f) : 0.0f;
        foreach (var kv in _baseTransforms)
        {
            TransformData tr = kv.Value with { Position = new Vector3(kv.Value.Position.X, kv.Value.Position.Y + pulse, kv.Value.Position.Z) };
            context.World.SetTransform(kv.Key, tr);
        }
    }

    private void DrawLiveHud(IGameContext context)
    {
        if (_engine is null) return;
        IHudView hud = context.Hud;
        hud.Clear();
        hud.DrawRect(16f, 16f, 520f, 76f, HudColor.PanelDark);
        hud.DrawOutline(16f, 16f, 520f, 76f, 2f, HudColor.AccentCyan);
        long score = _engine.Variables.TryGetValue("score", out long sv) ? sv : 0;
        long cleared = _engine.Variables.TryGetValue("cleared", out long cv) ? cv : 0;
        long breached = _engine.Variables.TryGetValue("breached", out long bv) ? bv : 0;
        hud.DrawText(28f, 28f, $"{{m.Name}} [{_policy}] T={_engine.Tick}/{_engine.Document.TotalTicks}", HudColor.White, 1.6f);
        hud.DrawText(28f, 56f, $"SCORE={score} CLEARED={cleared} BREACHED={breached}", HudColor.AccentGold, 1.5f);
    }

    private void FinalizeSummaryAndTrace()
    {
        if (_engine is null || _resolvedProjectRoot is null) return;
        if (!_traceWritten && !string.IsNullOrWhiteSpace(_traceOutPath))
        {
            LastSummary = BehaviorIrEngine.WriteTraceFromCheckpoints(
                _resolvedProjectRoot,
                {{m.Name}}Simulation.PrototypeName,
                {{m.Name}}Simulation.EntrySceneRelativePath,
                {{m.Name}}Simulation.BehaviorIrRelativePath,
                _policy,
                _engine.Document,
                _checkpoints,
                _engine.Variables,
                _traceOutPath!,
                _seed,
                _engine.TickDigests,
                _executionSource);
            _traceWritten = true;
            return;
        }
        LastSummary = new BehaviorIrRunSummary(
            _policy,
            _engine.RollingDigest,
            _engine.Tick,
            new Dictionary<string, long>(_engine.Variables, StringComparer.Ordinal));
    }

    private static string ResolveProjectRoot(string? explicitRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            string full = Path.GetFullPath(explicitRoot);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"Project root not found: '{full}'.");
            return full;
        }
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "gameplay", "behavior", "behavior_ir.json")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new FileNotFoundException("Unable to locate 'gameplay/behavior/behavior_ir.json' from project root or working directory.");
    }
}
""";
    }

    private static string BuildBehaviorIrLauncherProgramCs(PrototypeManifest m, string entrySceneRel) => $$"""
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;
using {{m.Name}}.GameLogic;

namespace {{m.Name}}.Launcher;

// Standalone zero-Authoring launcher driving {{m.Name}}Module via live GameHost (windowed or --headless Vulkan) or fast --headless-run (Spec 0372 / Spec 0373).
public static class Program
{
    public static int Main(string[] args)
    {
        bool headlessRun = false;
        bool exitOnComplete = false;
        string policy = "NoOp";
        string? traceOut = null;
        string? projectRoot = FindProjectRoot();
        ulong seed = {{m.Name}}Simulation.DefaultSeed;
        var captures = new Dictionary<ulong, string>();

        var hostOpts = new GameHostOptions
        {
            ApplicationName = "{{m.Name}}",
            SdkRoot = Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT"),
            FixedDeltaTime = 1.0f / {{m.Name}}Simulation.TickRateHz,
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
            InputActions = {{m.Name}}Module.CreateDefaultInputActions(),
        };

        for (int i = 0; i < args.Length; ++i)
        {
            string a = args[i];
            if (a == "--headless-run") headlessRun = true;
            else if (a == "--headless") hostOpts.Headless = true;
            else if (a == "--headless-size" && i + 1 < args.Length && TryParseSize(args[++i], out uint hw, out uint hh))
            {
                hostOpts.HeadlessWidth = hw;
                hostOpts.HeadlessHeight = hh;
            }
            else if (a == "--exit-on-complete") exitOnComplete = true;
            else if (a == "--capture-frame" && i + 1 < args.Length && TryParseCaptureSpec(args[++i], out ulong cTick, out string cPath))
                captures[cTick] = cPath;
            else if (a == "--policy" && i + 1 < args.Length) policy = args[++i];
            else if (a == "--trace-out" && i + 1 < args.Length) traceOut = args[++i];
            else if (a == "--project-root" && i + 1 < args.Length) projectRoot = args[++i];
            else if (a == "--seed" && i + 1 < args.Length && ulong.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong s)) seed = s;
            else if (a == "--catalog" && i + 1 < args.Length) hostOpts.CatalogPath = args[++i];
            else if (a == "--scene-guid" && i + 1 < args.Length && AssetGuid.TryParse(args[++i], out AssetGuid sg)) hostOpts.SceneGuid = sg;
            else if (a == "--sdk-root" && i + 1 < args.Length) hostOpts.SdkRoot = args[++i];
            else if (a == "--shader-manifest" && i + 1 < args.Length) hostOpts.ShaderManifestPath = args[++i];
            else if (a == "--replay" && i + 1 < args.Length) hostOpts.PlaybackReplayPath = args[++i];
            else if (a == "--timing-json" && i + 1 < args.Length) hostOpts.TimingReportPath = args[++i];
            else if (a == "--max-frames" && i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mf)) hostOpts.MaxFrames = mf;
            else if (a == "--no-validation") hostOpts.EnableValidationLayers = false;
            else
            {
                Console.Error.WriteLine($"Unknown or incomplete option: '{a}'");
                return GameHost.ExitInitOrConfigError;
            }
        }

        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
        {
            Console.Error.WriteLine("[{{m.Name}}] Project root containing atlantis.project.json not found.");
            return GameHost.ExitInitOrConfigError;
        }

        if (headlessRun)
        {
            try
            {
                if (string.Equals(policy, "all", StringComparison.OrdinalIgnoreCase))
                {
                    string outDir = traceOut ?? Path.Combine(projectRoot, ".atlantis", "headless_traces");
                    IReadOnlyList<BehaviorIrRunSummary> runs = {{m.Name}}Simulation.RunAllPoliciesAndWriteTraces(projectRoot, outDir, seed);
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true, prototype = "{{m.Name}}", runs }));
                }
                else
                {
                    var mod = new {{m.Name}}Module(projectRoot, policy, traceOut, seed, "offline_module");
                    mod.RunHeadlessToCompletion();
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true, prototype = "{{m.Name}}", summary = mod.LastSummary }));
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[{{m.Name}}] Headless run failed: {ex.Message}");
                return 1;
            }
        }

        LoadHostDefaults(projectRoot, hostOpts);
        string execSource = hostOpts.Headless ? "gamehost_headless" : "gamehost_windowed";
        var liveMod = new {{m.Name}}Module(projectRoot, policy, traceOut, seed, execSource, exitOnComplete, captures);
        return GameHost.Run(liveMod, hostOpts);
    }

    private static void LoadHostDefaults(string projectRoot, GameHostOptions opts)
    {
        string projJson = Path.Combine(projectRoot, "atlantis.project.json");
        if (File.Exists(projJson))
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(projJson));
            if (opts.SceneGuid == default && doc.RootElement.TryGetProperty("entrySceneGuid", out JsonElement sgEl) && AssetGuid.TryParse(sgEl.GetString(), out AssetGuid sg))
                opts.SceneGuid = sg;
        }
        if (string.IsNullOrWhiteSpace(opts.CatalogPath))
        {
            string pkgCat = Path.Combine(projectRoot, "cooked", "asset_catalog.txt");
            string devCat = Path.Combine(projectRoot, ".atlantis", "cooked", "asset_catalog.txt");
            opts.CatalogPath = File.Exists(pkgCat) ? pkgCat : devCat;
        }
        if (string.IsNullOrWhiteSpace(opts.ComponentsManifestPath))
        {
            string pkgComp = Path.Combine(projectRoot, "cooked", "scene_components_manifest.json");
            string devComp = Path.Combine(projectRoot, ".atlantis", "cooked", "scene_components_manifest.json");
            if (File.Exists(pkgComp)) opts.ComponentsManifestPath = pkgComp;
            else if (File.Exists(devComp)) opts.ComponentsManifestPath = devComp;
        }
        string localShaderManifest = Path.Combine(projectRoot, "shaders", "shader_manifest.json");
        if (string.IsNullOrWhiteSpace(opts.ShaderManifestPath) && File.Exists(localShaderManifest))
            opts.ShaderManifestPath = localShaderManifest;
        if (string.IsNullOrWhiteSpace(opts.SdkRoot) && File.Exists(localShaderManifest))
            opts.SdkRoot = projectRoot;
        string envArt = Path.Combine(projectRoot, "assets", "default_environment.aenv");
        string envMeta = Path.Combine(projectRoot, "assets", "default_environment.aenv.meta");
        if (string.IsNullOrWhiteSpace(opts.DefaultEnvironmentPath) && File.Exists(envArt) && File.Exists(envMeta))
        {
            opts.DefaultEnvironmentPath = envArt;
            opts.DefaultEnvironmentMetaPath = envMeta;
        }
    }

    private static bool TryParseSize(string text, out uint w, out uint h)
    {
        w = 0; h = 0;
        int sep = text.IndexOf('x');
        if (sep <= 0) sep = text.IndexOf('X');
        if (sep <= 0 || sep + 1 >= text.Length) return false;
        return uint.TryParse(text[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out w)
            && uint.TryParse(text[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out h);
    }

    private static bool TryParseCaptureSpec(string text, out ulong tick, out string outPath)
    {
        tick = 0; outPath = "";
        int sep = text.IndexOf(':');
        if (sep <= 0 || sep + 1 >= text.Length) return false;
        if (!ulong.TryParse(text[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out tick)) return false;
        outPath = text[(sep + 1)..];
        return !string.IsNullOrWhiteSpace(outPath);
    }

    private static string? FindProjectRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "atlantis.project.json"))
                    && File.Exists(Path.Combine(dir.FullName, "{{entrySceneRel}}".Replace('/', Path.DirectorySeparatorChar))))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
""";

    private static (float MinX, float MinY, float MaxX, float MaxY)? MapTouchZoneToRect(string? touchZone)
    {
        if (string.IsNullOrWhiteSpace(touchZone)) return null;
        return touchZone.Trim().ToLowerInvariant() switch
        {
            "top_half" or "north_half" or "top" => (0.0f, 0.0f, 1.0f, 0.5f),
            "bottom_half" or "south_half" or "bottom" => (0.0f, 0.5f, 1.0f, 1.0f),
            "left_half" or "left" => (0.0f, 0.0f, 0.5f, 1.0f),
            "right_half" or "right" => (0.5f, 0.0f, 1.0f, 1.0f),
            "full" => (0.0f, 0.0f, 1.0f, 1.0f),
            _ => null,
        };
    }

    // Generic v2 IGameModule: pooled 3D actor rendering, touch/keyboard bindings, Pause/Restart, resident soak & honest workload telemetry (Specs 0376 / 0384).
    private static string BuildBehaviorIrV2ModuleCs(PrototypeManifest m, BehaviorIrDocument ir)
    {
        var bindLines = new StringBuilder();
        if (ir.InputBindings is { Count: > 0 })
        {
            foreach (BehaviorInputBinding ib in ir.InputBindings)
            {
                string keys = string.Join(", ", ib.KeyHints.Select(MapKeyHintToKeyCode));
                bindLines.Append("        map.BindAction(\"").Append(ib.ActionId).Append("\", ").Append(keys).Append(");\n");
                var rect = MapTouchZoneToRect(ib.TouchZone);
                if (rect.HasValue)
                {
                    bindLines.Append(FormattableString.Invariant(
                        $"        map.BindTouchAction(\"{ib.ActionId}\", {rect.Value.MinX:0.###}f, {rect.Value.MinY:0.###}f, {rect.Value.MaxX:0.###}f, {rect.Value.MaxY:0.###}f);\n"));
                }
            }
        }
        else
        {
            foreach (BehaviorActionRule a in ir.Actions)
                bindLines.Append("        map.BindAction(\"").Append(a.Id).Append("\", ").Append(MapKeyHintToKeyCode(a.KeyHint)).Append(");\n");
        }
        bindLines.Append("        map.BindAction(\"pause\", KeyCode.P);\n");
        bindLines.Append("        map.BindTouchAction(\"pause\", 0.86f, 0.0f, 0.93f, 0.12f);\n");
        bindLines.Append("        map.BindAction(\"restart\", KeyCode.R);\n");
        bindLines.Append("        map.BindTouchAction(\"restart\", 0.93f, 0.0f, 1.0f, 0.12f);\n");
        string defaultPolicy = ir.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal).FirstOrDefault() ?? "NoOp";

        return $$"""
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;

namespace {{m.Name}}.GameLogic;

[AtlantisComponent]
public partial struct ProtectedAnchorConfig
{
    public int SlotIndex;
}

[AtlantisComponent]
public partial struct WritableNodeConfig
{
    public int SlotIndex;
}

// Generic v2 IGameModule driving BehaviorIrEngine with pooled live 3D actor rendering, touch/KBM input, Pause/Restart, resident soak & workload telemetry (Specs 0376 / 0384).
public sealed class {{m.Name}}Module : IGameModule
{
    private readonly string? _configuredProjectRoot;
    private readonly string _policy;
    private readonly string? _traceOutPath;
    private readonly ulong _seed;
    private readonly string _executionSource;
    private readonly bool _exitOnComplete;
    private readonly bool _interactiveMode;
    private readonly string? _scheduleOverridePath;
    private readonly string? _inputStreamPath;
    private readonly string? _workloadReportPath;
    private readonly string _workloadName;
    private readonly int _viewportW;
    private readonly int _viewportH;
    private readonly int _soakTargetCycles;
    private readonly double _soakTargetSeconds;
    private readonly string? _soakReportPath;
    private readonly Queue<string> _pendingActions = new();
    private readonly List<BehaviorIrCheckpoint> _checkpoints = new(16);
    private readonly List<BehaviorWorkloadSample> _workloadSamples = new(256);
    private readonly List<double> _cycleFrameMs = new(2048);
    private readonly List<object> _soakSamples = new(32);
    private readonly Dictionary<ulong, string> _captureRequests;
    private readonly Dictionary<EntityGuid, TransformData> _baseTransforms = new();
    private readonly Dictionary<string, (AssetGuid Mesh, AssetGuid Material)> _actorTemplates = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (EntityGuid Guid, string Key, bool Ready)> _liveActorEntities = new();
    private readonly Dictionary<string, Stack<EntityGuid>> _freeActorPool = new(StringComparer.Ordinal);
    private EntityGuid[] _batchGuids = new EntityGuid[64];
    private TransformData[] _batchTransforms = new TransformData[64];
    private (AssetGuid Mesh, AssetGuid Material)? _defaultActorTemplate;
    private SceneCameraInfo? _activeCamera;
    private string? _resolvedProjectRoot;
    private BehaviorIrEngine? _engine;
    private bool _traceWritten;
    private bool _soakReportWritten;
    private bool _hadLiveContext;
    private int _updateCalls;
    private int _minLogicalWindow = int.MaxValue;
    private int _minBoundWindow = int.MaxValue;
    private int _minSubmittedActorsWindow = int.MaxValue;
    private int _windowTicksChecked;
    private int _soakCyclesCompleted;
    private long _soakStartTimestamp;
    private long _lastUpdateTimestamp;
    private int _cycleGc0Start, _cycleGc1Start, _cycleGc2Start;

    public BehaviorIrEngine? Engine => _engine;
    public ulong Tick => _engine?.Tick ?? 0UL;
    public IReadOnlyDictionary<string, long>? Variables => _engine?.Variables;
    public BehaviorIrRunSummary? LastSummary { get; private set; }
    public IReadOnlyList<BehaviorWorkloadSample> WorkloadSamples => _workloadSamples;
    public int SoakCyclesCompleted => _soakCyclesCompleted;
    private bool IsResidentSoak => _soakTargetCycles > 0 || _soakTargetSeconds > 0.0;

    public {{m.Name}}Module()
        : this(null, OperatingSystem.IsAndroid() ? "Interactive" : "{{defaultPolicy}}", null, BehaviorIrEngine.DefaultSeed, OperatingSystem.IsAndroid() ? "android_activity" : "gamehost_windowed", false, null)
    {
    }

    public {{m.Name}}Module(
        string? projectRoot,
        string policy = "{{defaultPolicy}}",
        string? traceOutPath = null,
        ulong seed = BehaviorIrEngine.DefaultSeed,
        string executionSource = "offline_module",
        bool exitOnComplete = false,
        IReadOnlyDictionary<ulong, string>? captureRequests = null,
        string? scheduleOverridePath = null,
        string? inputStreamPath = null,
        string? workloadReportPath = null,
        string? workloadName = null,
        int viewportWidth = 1280,
        int viewportHeight = 720,
        int soakTargetCycles = 0,
        double soakTargetSeconds = 0.0,
        string? soakReportPath = null)
    {
        _configuredProjectRoot = projectRoot;
        _policy = policy;
        _traceOutPath = traceOutPath;
        _seed = seed;
        _executionSource = executionSource;
        _exitOnComplete = exitOnComplete;
        _interactiveMode = string.Equals(policy, "Interactive", StringComparison.OrdinalIgnoreCase);
        _captureRequests = captureRequests is not null ? new Dictionary<ulong, string>(captureRequests) : new Dictionary<ulong, string>();
        _scheduleOverridePath = scheduleOverridePath;
        _inputStreamPath = inputStreamPath;
        _workloadReportPath = workloadReportPath;
        _workloadName = string.IsNullOrWhiteSpace(workloadName) ? "baseline" : workloadName!;
        _viewportW = viewportWidth > 0 ? viewportWidth : 1280;
        _viewportH = viewportHeight > 0 ? viewportHeight : 720;
        _soakTargetCycles = Math.Max(0, soakTargetCycles);
        _soakTargetSeconds = Math.Max(0.0, soakTargetSeconds);
        _soakReportPath = soakReportPath;
    }

    public static InputActionMap CreateDefaultInputActions()
    {
        var map = new InputActionMap();
{{bindLines}}        return map;
    }

    // Standard reflection factory consumed by AtlantisGameActivity for Intent-driven runs (Spec 0388 R2).
    public static IGameModule CreateFromLaunchArgs(string dataRoot, IReadOnlyDictionary<string, string> args)
    {
        string policy = args.TryGetValue("policy", out string? p) && !string.IsNullOrWhiteSpace(p)
            ? p
            : (OperatingSystem.IsAndroid() ? "Interactive" : "{{defaultPolicy}}");
        string? workload = args.TryGetValue("workload", out string? wl) && !string.IsNullOrWhiteSpace(wl) ? wl : null;
        string? schedule = args.TryGetValue("schedule", out string? sc) && !string.IsNullOrWhiteSpace(sc) ? sc : null;
        if (string.IsNullOrWhiteSpace(schedule) && !string.IsNullOrWhiteSpace(workload))
        {
            string candidate = Path.Combine(dataRoot, "gameplay", "schedules", $"{workload}.schedule.json");
            if (!File.Exists(candidate))
                throw new FileNotFoundException($"Workload schedule not found: '{candidate}'.", candidate);
            schedule = candidate;
        }
        string? inputStream = args.TryGetValue("inputStream", out string? inp) && !string.IsNullOrWhiteSpace(inp) ? inp : null;
        string? traceOut = args.TryGetValue("traceOut", out string? tr) && !string.IsNullOrWhiteSpace(tr) ? tr : null;
        string? workloadReport = args.TryGetValue("workloadReport", out string? wr) && !string.IsNullOrWhiteSpace(wr) ? wr : null;
        string? soakReport = args.TryGetValue("soakReport", out string? sr) && !string.IsNullOrWhiteSpace(sr) ? sr : null;
        string execSource = args.TryGetValue("executionSource", out string? es) && !string.IsNullOrWhiteSpace(es)
            ? es
            : (OperatingSystem.IsAndroid() ? "android_activity" : "gamehost_windowed");
        bool exitOnComplete = args.TryGetValue("exitOnComplete", out string? eoc) &&
            (string.Equals(eoc, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(eoc, "1", StringComparison.Ordinal));
        int vpW = args.TryGetValue("viewportWidth", out string? vwStr) && int.TryParse(vwStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int vw) && vw > 0 ? vw : 1280;
        int vpH = args.TryGetValue("viewportHeight", out string? vhStr) && int.TryParse(vhStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int vh) && vh > 0 ? vh : 720;
        int soakCycles = args.TryGetValue("soakCycles", out string? scStr) && int.TryParse(scStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int scv) && scv > 0 ? scv : 0;
        double soakSeconds = args.TryGetValue("soakSeconds", out string? ssStr) && double.TryParse(ssStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double ssv) && double.IsFinite(ssv) && ssv > 0.0 ? ssv : 0.0;

        Dictionary<ulong, string>? captures = null;
        if (args.TryGetValue("captures", out string? capJson) && !string.IsNullOrWhiteSpace(capJson))
        {
            using JsonDocument doc = JsonDocument.Parse(capJson);
            captures = new Dictionary<ulong, string>();
            foreach (JsonProperty kv in doc.RootElement.EnumerateObject())
            {
                if (ulong.TryParse(kv.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong tick) &&
                    kv.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(kv.Value.GetString()))
                {
                    captures[tick] = kv.Value.GetString()!;
                }
            }
        }

        return new {{m.Name}}Module(
            dataRoot, policy, traceOut, {{m.Name}}Simulation.DefaultSeed, execSource, exitOnComplete, captures,
            schedule, inputStream, workloadReport, workload, vpW, vpH, soakCycles, soakSeconds, soakReport);
    }

    // Standard reflection utility hook running in-APK real-kernel ARM64 O1 timing against packaged optimization_state.json (Spec 0388 R2).
    public static int RunLaunchUtility(string dataRoot, IReadOnlyDictionary<string, string> args)
    {
        string mode = args.TryGetValue("mode", out string? m) ? m : string.Empty;
        if (!string.Equals(mode, "o1_bench", StringComparison.Ordinal))
            throw new InvalidOperationException($"Unsupported launch utility mode '{mode}'.");
        if (!args.TryGetValue("o1BenchOut", out string? outPath) || string.IsNullOrWhiteSpace(outPath))
            throw new ArgumentException("Missing required 'o1BenchOut' path for o1_bench mode.");

        string policy = args.TryGetValue("policy", out string? p) && !string.IsNullOrWhiteSpace(p) ? p : "SweepAlt";
        string workload = args.TryGetValue("workload", out string? wl) && !string.IsNullOrWhiteSpace(wl) ? wl : "hr_1k";
        string? schedule = args.TryGetValue("schedule", out string? sc) && !string.IsNullOrWhiteSpace(sc) ? sc : null;
        if (string.IsNullOrWhiteSpace(schedule))
        {
            string candidate = Path.Combine(dataRoot, "gameplay", "schedules", $"{workload}.schedule.json");
            if (!File.Exists(candidate))
                throw new FileNotFoundException($"Workload schedule not found: '{candidate}'.", candidate);
            schedule = candidate;
        }
        int warmup = args.TryGetValue("o1Warmup", out string? wStr) && int.TryParse(wStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int wv) && wv >= 0 ? wv : 3;
        int runs = args.TryGetValue("o1Runs", out string? rStr) && int.TryParse(rStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rv) && rv > 0 ? rv : 9;

        bool o1StateInProject = BehaviorIrEngine.ReadO1OptimizedKernelFromProject(dataRoot, defaultValue: false);
        BehaviorIrEngine eng = {{m.Name}}Simulation.CreateEngine(
            dataRoot, policy, interactiveMode: false, scheduleOverridePath: schedule,
            recordTickDigests: false, useOptimizedKernel: null);
        ulong totalTicks = eng.Document.TotalTicks;

        for (int w = 0; w < warmup; ++w)
        {
            eng.Reset();
            for (ulong t = 1UL; t <= totalTicks; ++t) eng.StepTick();
        }

        double[] samples = new double[runs];
        double sumMs = 0.0;
        long allocMin = long.MaxValue, allocMax = 0L;
        for (int r = 0; r < runs; ++r)
        {
            eng.Reset();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long ts0 = Stopwatch.GetTimestamp();
            for (ulong t = 1UL; t <= totalTicks; ++t) eng.StepTick();
            long ts1 = Stopwatch.GetTimestamp();
            long alloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - a0);
            double ms = (ts1 - ts0) * 1000.0 / Stopwatch.Frequency;
            samples[r] = Math.Round(ms, 4);
            sumMs += ms;
            if (alloc < allocMin) allocMin = alloc;
            if (alloc > allocMax) allocMax = alloc;
        }
        double[] sorted = (double[])samples.Clone();
        Array.Sort(sorted);
        double p50 = sorted[sorted.Length / 2];
        double p95 = sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(sorted.Length * 0.95) - 1)];

        var report = new
        {
            schema = "atlantis.o1_bench_report/1",
            prototypeName = {{m.Name}}Simulation.PrototypeName,
            policy,
            workload,
            o1Enabled = eng.UsesOptimizedKernel,
            o1StateInProject,
            digestRecorded = false,
            warmup,
            runs,
            totalTicks,
            samplesMs = samples,
            gameplayStepP50Ms = Math.Round(p50, 4),
            gameplayStepP95Ms = Math.Round(p95, 4),
            gameplayStepMeanMs = Math.Round(sumMs / runs, 4),
            minAllocBytes = allocMin == long.MaxValue ? 0L : allocMin,
            maxAllocBytes = allocMax,
            score = eng.Variables.TryGetValue("score", out long scVal) ? scVal : 0L,
            processId = Environment.ProcessId,
        };
        string full = Path.GetFullPath(outPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string tmp = full + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
        File.Move(tmp, full, overwrite: true);
        return GameHost.ExitOk;
    }

    public void EnqueueAction(string actionId)
    {
        if (!string.IsNullOrWhiteSpace(actionId)) _pendingActions.Enqueue(actionId);
    }

    public void OnStart(IGameContext ctx)
    {
        _checkpoints.Clear();
        _workloadSamples.Clear();
        _cycleFrameMs.Clear();
        _soakSamples.Clear();
        _pendingActions.Clear();
        _baseTransforms.Clear();
        _actorTemplates.Clear();
        _liveActorEntities.Clear();
        _freeActorPool.Clear();
        _defaultActorTemplate = null;
        _traceWritten = false;
        _soakReportWritten = false;
        _hadLiveContext = ctx is not null;
        _updateCalls = 0;
        _minLogicalWindow = int.MaxValue;
        _minBoundWindow = int.MaxValue;
        _minSubmittedActorsWindow = int.MaxValue;
        _windowTicksChecked = 0;
        _soakCyclesCompleted = 0;
        _soakStartTimestamp = Stopwatch.GetTimestamp();
        _lastUpdateTimestamp = 0L;
        _cycleGc0Start = GC.CollectionCount(0);
        _cycleGc1Start = GC.CollectionCount(1);
        _cycleGc2Start = GC.CollectionCount(2);
        LastSummary = null;

        string root = ResolveProjectRoot(_configuredProjectRoot);
        _resolvedProjectRoot = root;
        // Skip per-tick SHA-256 digesting when no trace output is requested (Timing mode, ADR 0408 D2).
        bool recordDigests = !string.IsNullOrWhiteSpace(_traceOutPath);
        _engine = {{m.Name}}Simulation.CreateEngine(root, _policy, _interactiveMode, _scheduleOverridePath, recordDigests);
        if (!string.IsNullOrWhiteSpace(_inputStreamPath))
            _engine.SetInputStream(BehaviorIrEngine.LoadInputStream(_inputStreamPath!));

        string scenePath = Path.Combine(root, {{m.Name}}Simulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var (renderables, activeCam) = BehaviorIrEngine.LoadSceneMetadataFromSceneTxt(scenePath);
        _activeCamera = activeCam;

        if (_engine.Document.Presentation?.ActorMeshes is not null)
        {
            foreach (var kv in _engine.Document.Presentation.ActorMeshes)
            {
                string keyGuid = kv.Value.ToLowerInvariant();
                if (!renderables.TryGetValue(keyGuid, out var assets)) continue;
                if (!AssetGuid.TryParse(assets.MeshGuid, out AssetGuid meshId) || !AssetGuid.TryParse(assets.MaterialGuid, out AssetGuid matId)) continue;
                _actorTemplates[kv.Key] = (meshId, matId);
                _defaultActorTemplate ??= (meshId, matId);
                if (ctx is not null && EntityGuid.TryParse(keyGuid, out EntityGuid tplEntity) && ctx.World.Exists(tplEntity))
                    ctx.Commands.SetActive(tplEntity, false);
            }
        }

        if (ctx is not null)
        {
            foreach (BehaviorActionRule act in _engine.Document.Actions)
            {
                if (EntityGuid.TryParse(act.EntityGuid, out EntityGuid guid)
                    && ctx.World.Exists(guid)
                    && (!ctx.World.TryGetParent(guid, out EntityGuid parent) || parent.IsNil))
                    _baseTransforms[guid] = ctx.World.GetTransform(guid);
            }
        }
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_engine is null)
            throw new InvalidOperationException("{{m.Name}}Module.OnFixedTick called before OnStart.");

        if (_interactiveMode && context is not null)
        {
            if (context.Actions.WasActionJustPressed("restart"))
            {
                ResetLiveRun(context);
                return;
            }
            if (context.Actions.WasActionJustPressed("pause"))
            {
                _engine.SetPaused(!_engine.IsPaused);
                return;
            }
        }
        if (_engine.IsPaused || _engine.Tick >= _engine.Document.TotalTicks) return;

        string? manualAction = _pendingActions.Count > 0 ? _pendingActions.Dequeue() : null;
        if (manualAction is null && _interactiveMode && context is not null)
        {
            foreach (BehaviorActionRule act in _engine.Document.Actions)
            {
                if (context.Actions.WasActionJustPressed(act.Id))
                {
                    manualAction = act.Id;
                    break;
                }
            }
        }

        long allocBefore = _workloadReportPath is not null ? GC.GetAllocatedBytesForCurrentThread() : 0L;
        long tsBefore = _workloadReportPath is not null ? Stopwatch.GetTimestamp() : 0L;
        _engine.StepTick(manualAction);
        double tickMs = _workloadReportPath is not null ? (Stopwatch.GetTimestamp() - tsBefore) * 1000.0 / Stopwatch.Frequency : 0.0;
        long allocDelta = _workloadReportPath is not null ? Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore) : 0L;

        ulong t = _engine.Tick;
        if (!string.IsNullOrWhiteSpace(_traceOutPath) && (t % _engine.Document.CheckpointIntervalTicks == 0UL || t == _engine.Document.TotalTicks))
            _checkpoints.Add(_engine.CaptureCheckpoint());

        if (context is not null)
        {
            _hadLiveContext = true;
            SyncVisualFeedback(context);
            SyncActorInstances(context);
        }

        // O(1) zero-alloc per-tick sustained-window assertions across every tick 301..900 (Spec 0384 R3 / M2).
        if (t >= 301UL && t <= 900UL)
        {
            int logicalNow = _engine.GetActiveActorCount();
            if (logicalNow < _minLogicalWindow) _minLogicalWindow = logicalNow;
            if (context is not null)
            {
                int boundNow = _liveActorEntities.Count;
                if (boundNow < _minBoundWindow) _minBoundWindow = boundNow;
                if (boundNow < _minSubmittedActorsWindow) _minSubmittedActorsWindow = boundNow;
            }
            _windowTicksChecked++;
        }

        if (_workloadReportPath is not null && ShouldSampleWorkloadTick(t, _engine.Document.TotalTicks))
        {
            // Offline runs without a live GPU context emit null for sceneBound/submittedInstances instead of fabricating counts (M2).
            int? boundCount = context is not null ? _liveActorEntities.Count : null;
            int? submittedActors = context is not null ? _liveActorEntities.Count : null;
            int? totalSceneDraws = context is not null ? (int)context.Diagnostics.LastFrameStats.SubmittedDrawItems : null;
            _workloadSamples.Add(_engine.CaptureWorkloadSample(_activeCamera, _viewportW, _viewportH, boundCount, submittedActors, tickMs, allocDelta, totalSceneDrawItems: totalSceneDraws));
        }

        if (t == _engine.Document.TotalTicks && !IsResidentSoak)
            FinalizeSummaryAndTrace();
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
        if (_engine is null || context is null) return;
        _updateCalls++;
        if (IsResidentSoak)
        {
            long nowTs = Stopwatch.GetTimestamp();
            if (_lastUpdateTimestamp > 0L)
            {
                double dtMs = (nowTs - _lastUpdateTimestamp) * 1000.0 / Stopwatch.Frequency;
                if (double.IsFinite(dtMs) && dtMs > 0.0) _cycleFrameMs.Add(dtMs);
            }
            _lastUpdateTimestamp = nowTs;
        }
        DrawLiveHud(context);

        if (_updateCalls > 1 && _captureRequests.Count > 0)
        {
            List<ulong>? done = null;
            foreach (var kv in _captureRequests)
            {
                if (_engine.Tick < kv.Key) continue;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(kv.Value));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                context.Diagnostics.CaptureFramePng(kv.Value);
                (done ??= new List<ulong>()).Add(kv.Key);
            }
            if (done is not null)
            {
                foreach (ulong k in done) _captureRequests.Remove(k);
            }
        }

        if (IsResidentSoak && _engine.Tick >= _engine.Document.TotalTicks)
        {
            RecordCompletedSoakCycle(isLive: true);
            double elapsedSec = (Stopwatch.GetTimestamp() - _soakStartTimestamp) / (double)Stopwatch.Frequency;
            bool cyclesDone = _soakTargetCycles <= 0 || _soakCyclesCompleted >= _soakTargetCycles;
            bool secondsDone = _soakTargetSeconds <= 0.0 || elapsedSec >= _soakTargetSeconds;
            if (cyclesDone && secondsDone)
            {
                FinalizeSummaryAndTrace();
                WriteResidentSoakReport(elapsedSec);
                context.RequestExit();
            }
            else
            {
                ResetLiveRun(context);
            }
            return;
        }

        if (_exitOnComplete && _engine.Tick >= _engine.Document.TotalTicks && _captureRequests.Count == 0 && _updateCalls > 1)
            context.RequestExit();
    }

    public void OnShutdown(IGameContext context)
    {
        if (_engine is not null && LastSummary is null)
            FinalizeSummaryAndTrace();
        if (IsResidentSoak && !_soakReportWritten && _soakSamples.Count > 0)
            WriteResidentSoakReport((Stopwatch.GetTimestamp() - _soakStartTimestamp) / (double)Stopwatch.Frequency);
        _pendingActions.Clear();
        _baseTransforms.Clear();
        _liveActorEntities.Clear();
        _freeActorPool.Clear();
        _engine = null;
    }

    public void RunHeadlessToCompletion()
    {
        OnStart(null!);
        float fixedDt = 1.0f / {{m.Name}}Simulation.TickRateHz;
        ulong total = _engine!.Document.TotalTicks;
        if (IsResidentSoak)
        {
            int targetCycles = Math.Max(1, _soakTargetCycles);
            while (true)
            {
                long cycTs = Stopwatch.GetTimestamp();
                for (ulong i = 0UL; i < total; ++i)
                    OnFixedTick(null!, fixedDt);
                double cycMs = (Stopwatch.GetTimestamp() - cycTs) * 1000.0 / Stopwatch.Frequency;
                _cycleFrameMs.Add(Math.Max(0.0001, cycMs / Math.Max(1UL, total)));
                RecordCompletedSoakCycle(isLive: false);
                double elapsedSec = (Stopwatch.GetTimestamp() - _soakStartTimestamp) / (double)Stopwatch.Frequency;
                if (_soakCyclesCompleted >= targetCycles && elapsedSec >= _soakTargetSeconds)
                {
                    FinalizeSummaryAndTrace();
                    WriteResidentSoakReport(elapsedSec);
                    break;
                }
                ResetLiveRun(null);
            }
        }
        else
        {
            for (ulong i = 0UL; i < total; ++i)
                OnFixedTick(null!, fixedDt);
        }
        OnShutdown(null!);
    }

    private void RecordCompletedSoakCycle(bool isLive)
    {
        _soakCyclesCompleted++;
        double elapsedSec = (Stopwatch.GetTimestamp() - _soakStartTimestamp) / (double)Stopwatch.Frequency;
        double[] sorted = _cycleFrameMs.ToArray();
        Array.Sort(sorted);
        double Pct(double q) => sorted.Length == 0 ? 0.0 : sorted[(int)Math.Min(sorted.Length - 1, Math.Max(0, Math.Ceiling(sorted.Length * q) - 1))];
        double p50 = Pct(0.50);
        double p95 = Pct(0.95);
        double p99 = Pct(0.99);
        double maxMs = sorted.Length == 0 ? 0.0 : sorted[^1];
        long workingSet = 0L, peakWorkingSet = 0L;
        try
        {
            using Process proc = Process.GetCurrentProcess();
            proc.Refresh();
            workingSet = proc.WorkingSet64;
            peakWorkingSet = proc.PeakWorkingSet64;
        }
        catch { }
        if (workingSet <= 0L) workingSet = ReadProcStatusBytes("VmRSS:");
        if (peakWorkingSet <= 0L) peakWorkingSet = ReadProcStatusBytes("VmHWM:");
        if (peakWorkingSet <= 0L) peakWorkingSet = workingSet;
        int gc0 = Math.Max(0, GC.CollectionCount(0) - _cycleGc0Start);
        int gc1 = Math.Max(0, GC.CollectionCount(1) - _cycleGc1Start);
        int gc2 = Math.Max(0, GC.CollectionCount(2) - _cycleGc2Start);
        int pooled = 0;
        foreach (var stack in _freeActorPool.Values) pooled += stack.Count;

        _soakSamples.Add(new
        {
            cycle = _soakCyclesCompleted,
            elapsedSec = Math.Round(elapsedSec, 4),
            exitCode = 0,
            residentSingleProcess = true,
            isLiveHost = isLive,
            frameCount = sorted.Length,
            frameP50Ms = Math.Round(p50, 4),
            frameP95Ms = Math.Round(p95, 4),
            frameP99Ms = Math.Round(p99, 4),
            frameMaxMs = Math.Round(maxMs, 4),
            workingSetBytes = workingSet,
            peakWorkingSetBytes = workingSet > 0L ? workingSet : peakWorkingSet,
            processPeakWorkingSetBytes = peakWorkingSet,
            managedHeapBytes = GC.GetTotalMemory(false),
            gcGen0Collections = gc0,
            gcGen1Collections = gc1,
            gcGen2Collections = gc2,
            activeActorEntities = _liveActorEntities.Count,
            pooledActorEntities = pooled,
            finalScore = _engine?.Variables.TryGetValue("score", out long sc) == true ? sc : 0L,
        });
    }

    private void WriteResidentSoakReport(double durationSeconds)
    {
        if (_soakReportWritten || string.IsNullOrWhiteSpace(_soakReportPath)) return;
        _soakReportWritten = true;
        var doc = new
        {
            schema = "atlantis.resident_soak_report/1",
            prototypeName = {{m.Name}}Simulation.PrototypeName,
            workload = _workloadName,
            policy = _policy,
            residentSingleProcess = true,
            processId = Environment.ProcessId,
            usesOptimizedKernel = _engine?.UsesOptimizedKernel ?? false,
            durationSeconds = Math.Round(durationSeconds, 4),
            cyclesCompleted = _soakCyclesCompleted,
            samples = _soakSamples,
        };
        string full = Path.GetFullPath(_soakReportPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
    }

    private static long ReadProcStatusBytes(string fieldPrefix)
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/proc/self/status")) return 0L;
        try
        {
            foreach (string line in File.ReadLines("/proc/self/status"))
            {
                if (!line.StartsWith(fieldPrefix, StringComparison.Ordinal)) continue;
                ReadOnlySpan<char> rest = line.AsSpan(fieldPrefix.Length).Trim();
                int end = 0;
                while (end < rest.Length && char.IsDigit(rest[end])) end++;
                if (end > 0 && long.TryParse(rest.Slice(0, end), NumberStyles.Integer, CultureInfo.InvariantCulture, out long kib) && kib > 0L)
                    return kib * 1024L;
                break;
            }
        }
        catch { }
        return 0L;
    }

    private void ResetLiveRun(IGameContext? context)
    {
        _engine!.Reset();
        _checkpoints.Clear();
        _workloadSamples.Clear();
        _cycleFrameMs.Clear();
        _pendingActions.Clear();
        _traceWritten = false;
        _lastUpdateTimestamp = 0L;
        _minLogicalWindow = int.MaxValue;
        _minBoundWindow = int.MaxValue;
        _minSubmittedActorsWindow = int.MaxValue;
        _windowTicksChecked = 0;
        _cycleGc0Start = GC.CollectionCount(0);
        _cycleGc1Start = GC.CollectionCount(1);
        _cycleGc2Start = GC.CollectionCount(2);
        LastSummary = null;
        if (context is not null)
        {
            foreach (var kv in _liveActorEntities)
            {
                context.Commands.SetActive(kv.Value.Guid, false);
                if (!_freeActorPool.TryGetValue(kv.Value.Key, out Stack<EntityGuid>? stack))
                {
                    stack = new Stack<EntityGuid>();
                    _freeActorPool[kv.Value.Key] = stack;
                }
                stack.Push(kv.Value.Guid);
            }
        }
        _liveActorEntities.Clear();
    }

    private void SyncActorInstances(IGameContext context)
    {
        if (_engine is null || !_defaultActorTemplate.HasValue) return;
        IReadOnlyList<BehaviorActor> actors = _engine.Actors;
        int batchCount = 0;

        for (int i = 0; i < actors.Count; ++i)
        {
            BehaviorActor a = actors[i];
            if (a.Active)
            {
                var tr = new TransformData
                {
                    Position = new Vector3((float)a.X, (float)a.Y, (float)a.Z),
                    EulerAnglesRadians = Vector3.Zero,
                    Scale = Vector3.One,
                };
                if (_liveActorEntities.TryGetValue(i, out var slot))
                {
                    if (!slot.Ready)
                        _liveActorEntities[i] = (slot.Guid, slot.Key, true);
                    AppendBatchTransform(slot.Guid, tr, ref batchCount);
                }
                else
                {
                    string presKey = ResolveActorPresentationKey(a.Kind);
                    (AssetGuid Mesh, AssetGuid Material) tpl = _actorTemplates.TryGetValue(presKey, out var found) ? found : _defaultActorTemplate.Value;
                    if (_freeActorPool.TryGetValue(presKey, out Stack<EntityGuid>? stack) && stack.Count > 0)
                    {
                        EntityGuid reused = stack.Pop();
                        context.Commands.SetActive(reused, true);
                        _liveActorEntities[i] = (reused, presKey, true);
                        AppendBatchTransform(reused, tr, ref batchCount);
                    }
                    else
                    {
                        EntityGuid spawned = context.Commands.Spawn(tr, tpl.Mesh, tpl.Material, active: true);
                        _liveActorEntities[i] = (spawned, presKey, false);
                    }
                }
            }
            else if (_liveActorEntities.TryGetValue(i, out var dead))
            {
                context.Commands.SetActive(dead.Guid, false);
                if (!_freeActorPool.TryGetValue(dead.Key, out Stack<EntityGuid>? stack))
                {
                    stack = new Stack<EntityGuid>();
                    _freeActorPool[dead.Key] = stack;
                }
                stack.Push(dead.Guid);
                _liveActorEntities.Remove(i);
            }
        }

        if (batchCount > 0)
            context.World.SetTransforms(_batchGuids.AsSpan(0, batchCount), _batchTransforms.AsSpan(0, batchCount));
    }

    private void AppendBatchTransform(EntityGuid guid, TransformData tr, ref int count)
    {
        if (count >= _batchGuids.Length)
        {
            int next = _batchGuids.Length * 2;
            Array.Resize(ref _batchGuids, next);
            Array.Resize(ref _batchTransforms, next);
        }
        _batchGuids[count] = guid;
        _batchTransforms[count] = tr;
        count++;
    }

    private string ResolveActorPresentationKey(string kind)
    {
        if (_engine?.Document.ActorTypes is not null
            && _engine.Document.ActorTypes.TryGetValue(kind, out BehaviorActorTypeDef? def)
            && !string.IsNullOrEmpty(def.PresentationKey))
            return def.PresentationKey!;
        return kind;
    }

    private static bool ShouldSampleWorkloadTick(ulong tick, ulong totalTicks) =>
        tick == 1UL || tick == 250UL || tick == 301UL || tick == 600UL || tick == 900UL || tick == totalTicks || tick % 10UL == 0UL;

    private void SyncVisualFeedback(IGameContext context)
    {
        if (_engine is null || _baseTransforms.Count == 0) return;
        int activeActors = _engine.GetActiveActorCount();
        float pulse = activeActors > 0 ? 0.12f * MathF.Sin((float)_engine.Tick * 0.25f) : 0.0f;
        foreach (var kv in _baseTransforms)
        {
            TransformData tr = kv.Value with { Position = new Vector3(kv.Value.Position.X, kv.Value.Position.Y + pulse, kv.Value.Position.Z) };
            context.World.SetTransform(kv.Key, tr);
        }
    }

    private void DrawLiveHud(IGameContext context)
    {
        if (_engine is null) return;
        IHudView hud = context.Hud;
        hud.Clear();
        long integrity = _engine.Variables.TryGetValue("integrity", out long iv) ? iv : 100L;
        string state = _engine.IsPaused ? "PAUSED"
            : integrity <= 0L ? "DEFEAT"
            : _engine.Tick >= _engine.Document.TotalTicks ? "VICTORY"
            : "PLAYING";
        int active = _engine.GetActiveActorCount();
        string header = $"{{m.Name}} [{_policy}] {state} T={_engine.Tick}/{_engine.Document.TotalTicks} ACT={active}";
        var parts = new List<string>(6);
        IReadOnlyList<string>? counters = _engine.Document.Presentation?.HudCounters;
        if (counters is { Count: > 0 })
        {
            for (int i = 0; i < counters.Count; ++i)
            {
                string c = counters[i];
                long v = _engine.Variables.TryGetValue(c, out long cv) ? cv : 0L;
                parts.Add($"{c.ToUpperInvariant()}={v}");
            }
        }
        else
        {
            long score = _engine.Variables.TryGetValue("score", out long sv) ? sv : 0L;
            long cleared = _engine.Variables.TryGetValue("cleared", out long cv) ? cv : 0L;
            long breached = _engine.Variables.TryGetValue("breached", out long bv) ? bv : 0L;
            parts.Add($"SCORE={score}");
            parts.Add($"CLEARED={cleared}");
            parts.Add($"BREACHED={breached}");
        }
        string counterLine = string.Join(" ", parts);
        float boxW = MathF.Max(640f, 48f + MathF.Max(header.Length * 12.8f, counterLine.Length * 12.0f));
        hud.DrawRect(16f, 16f, boxW, 82f, HudColor.PanelDark);
        hud.DrawOutline(16f, 16f, boxW, 82f, 2f, HudColor.AccentCyan);
        hud.DrawText(28f, 26f, header, HudColor.White, 1.5f);
        hud.DrawText(28f, 58f, counterLine, HudColor.AccentGold, 1.4f);
    }

    private void FinalizeSummaryAndTrace()
    {
        if (_engine is null || _resolvedProjectRoot is null) return;
        if (_workloadReportPath is not null)
        {
            int? minLog = _windowTicksChecked > 0 ? _minLogicalWindow : null;
            int? minBnd = _hadLiveContext && _windowTicksChecked > 0 ? _minBoundWindow : null;
            int? minSub = _hadLiveContext && _windowTicksChecked > 0 ? _minSubmittedActorsWindow : null;
            BehaviorIrEngine.WriteWorkloadReport(
                _workloadReportPath, {{m.Name}}Simulation.PrototypeName, _workloadName, _policy, _viewportW, _viewportH, _workloadSamples,
                gpuTelemetryAvailable: _hadLiveContext,
                minLogicalActive301To900: minLog,
                minSceneBound301To900: minBnd,
                minSubmittedActors301To900: minSub,
                windowTicksChecked: _windowTicksChecked);
        }
        if (!_traceWritten && !string.IsNullOrWhiteSpace(_traceOutPath))
        {
            LastSummary = BehaviorIrEngine.WriteTraceFromCheckpoints(
                _resolvedProjectRoot,
                {{m.Name}}Simulation.PrototypeName,
                {{m.Name}}Simulation.EntrySceneRelativePath,
                {{m.Name}}Simulation.BehaviorIrRelativePath,
                _policy,
                _engine.Document,
                _checkpoints,
                _engine.Variables,
                _traceOutPath!,
                _seed,
                _engine.TickDigests,
                _executionSource,
                importRecordSha256: null,
                schedulePathOverride: _scheduleOverridePath);
            _traceWritten = true;
            return;
        }
        LastSummary = new BehaviorIrRunSummary(
            _policy,
            _engine.RecordsTickDigests ? _engine.RollingDigest : null,
            _engine.Tick,
            new Dictionary<string, long>(_engine.Variables, StringComparer.Ordinal),
            DigestRecorded: _engine.RecordsTickDigests);
    }

    private static string ResolveProjectRoot(string? explicitRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            string full = Path.GetFullPath(explicitRoot);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"Project root not found: '{full}'.");
            return full;
        }
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "gameplay", "behavior", "behavior_ir.json")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new FileNotFoundException("Unable to locate 'gameplay/behavior/behavior_ir.json' from project root or working directory.");
    }
}
""";
    }

    private static string BuildBehaviorIrV2LauncherProgramCs(PrototypeManifest m, string entrySceneRel) => $$"""
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;
using {{m.Name}}.GameLogic;

namespace {{m.Name}}.Launcher;

// Standalone zero-Authoring v2 launcher driving live GameHost or offline --headless-run with non-spoofable provenance, resident soak & workload flags (Specs 0376 / 0384).
public static class Program
{
    public static int Main(string[] args)
    {
        bool headlessRun = false;
        bool exitOnComplete = false;
        string policy = "NoOp";
        string? traceOut = null;
        string? projectRoot = FindProjectRoot();
        string? scheduleOverride = null;
        string? inputStreamPath = null;
        string? workloadReportPath = null;
        string? workloadName = null;
        int soakCycles = 0;
        double soakSeconds = 0.0;
        string? soakReportPath = null;
        ulong seed = {{m.Name}}Simulation.DefaultSeed;
        var captures = new Dictionary<ulong, string>();

        var hostOpts = new GameHostOptions
        {
            ApplicationName = "{{m.Name}}",
            SdkRoot = Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT"),
            FixedDeltaTime = 1.0f / {{m.Name}}Simulation.TickRateHz,
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
            InputActions = {{m.Name}}Module.CreateDefaultInputActions(),
        };

        for (int i = 0; i < args.Length; ++i)
        {
            string a = args[i];
            if (a == "--headless-run") headlessRun = true;
            else if (a == "--headless") hostOpts.Headless = true;
            else if (a == "--headless-size" && i + 1 < args.Length && TryParseSize(args[++i], out uint hw, out uint hh))
            {
                hostOpts.HeadlessWidth = hw;
                hostOpts.HeadlessHeight = hh;
            }
            else if (a == "--exit-on-complete") exitOnComplete = true;
            else if (a == "--capture-frame" && i + 1 < args.Length && TryParseCaptureSpec(args[++i], out ulong cTick, out string cPath))
                captures[cTick] = cPath;
            else if (a == "--policy" && i + 1 < args.Length) policy = args[++i];
            else if (a == "--trace-out" && i + 1 < args.Length) traceOut = args[++i];
            else if (a == "--schedule" && i + 1 < args.Length) scheduleOverride = args[++i];
            else if (a == "--workload" && i + 1 < args.Length) workloadName = args[++i];
            else if (a == "--input-stream" && i + 1 < args.Length) inputStreamPath = args[++i];
            else if (a == "--workload-report" && i + 1 < args.Length) workloadReportPath = args[++i];
            else if (a == "--soak-cycles" && i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sc) && sc > 0) soakCycles = sc;
            else if (a == "--soak-seconds" && i + 1 < args.Length && double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out double ss) && ss > 0.0) soakSeconds = ss;
            else if (a == "--soak-report" && i + 1 < args.Length) soakReportPath = args[++i];
            else if (a == "--project-root" && i + 1 < args.Length) projectRoot = args[++i];
            else if (a == "--seed" && i + 1 < args.Length && ulong.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong s)) seed = s;
            else if (a == "--catalog" && i + 1 < args.Length) hostOpts.CatalogPath = args[++i];
            else if (a == "--scene-guid" && i + 1 < args.Length && AssetGuid.TryParse(args[++i], out AssetGuid sg)) hostOpts.SceneGuid = sg;
            else if (a == "--sdk-root" && i + 1 < args.Length) hostOpts.SdkRoot = args[++i];
            else if (a == "--shader-manifest" && i + 1 < args.Length) hostOpts.ShaderManifestPath = args[++i];
            else if (a == "--replay" && i + 1 < args.Length) hostOpts.PlaybackReplayPath = args[++i];
            else if (a == "--timing-json" && i + 1 < args.Length) hostOpts.TimingReportPath = args[++i];
            else if (a == "--max-frames" && i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mf)) hostOpts.MaxFrames = mf;
            else if (a == "--no-validation") hostOpts.EnableValidationLayers = false;
            else
            {
                Console.Error.WriteLine($"Unknown or incomplete option: '{a}'");
                return GameHost.ExitInitOrConfigError;
            }
        }

        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
        {
            Console.Error.WriteLine("[{{m.Name}}] Project root containing atlantis.project.json not found.");
            return GameHost.ExitInitOrConfigError;
        }
        if (string.IsNullOrWhiteSpace(scheduleOverride) && !string.IsNullOrWhiteSpace(workloadName))
        {
            string candidate = Path.Combine(projectRoot, "gameplay", "schedules", $"{workloadName}.schedule.json");
            if (!File.Exists(candidate))
            {
                Console.Error.WriteLine($"[{{m.Name}}] Workload schedule not found: '{candidate}'.");
                return GameHost.ExitInitOrConfigError;
            }
            scheduleOverride = candidate;
        }

        int vpW = (int)(hostOpts.HeadlessWidth > 0 ? hostOpts.HeadlessWidth : 1280u);
        int vpH = (int)(hostOpts.HeadlessHeight > 0 ? hostOpts.HeadlessHeight : 720u);

        if (headlessRun)
        {
            try
            {
                if (string.Equals(policy, "all", StringComparison.OrdinalIgnoreCase))
                {
                    if (soakCycles > 0 || soakSeconds > 0.0)
                    {
                        Console.Error.WriteLine("[{{m.Name}}] --soak-cycles/--soak-seconds cannot be combined with --policy all.");
                        return GameHost.ExitInitOrConfigError;
                    }
                    string outDir = traceOut ?? Path.Combine(projectRoot, ".atlantis", "headless_traces");
                    BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(projectRoot, {{m.Name}}Simulation.BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar)));
                    var runs = new List<BehaviorIrRunSummary>(ir.Policies.Count);
                    foreach (string pol in ir.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal))
                    {
                        string polTrace = Path.Combine(outDir, $"{pol}.trace.json");
                        string? polWlReport = ResolvePerPolicyWorkloadReportPath(workloadReportPath, pol);
                        var mod = new {{m.Name}}Module(
                            projectRoot, pol, polTrace, seed, "offline_module",
                            false, null, scheduleOverride, inputStreamPath, polWlReport, workloadName, vpW, vpH);
                        mod.RunHeadlessToCompletion();
                        runs.Add(mod.LastSummary ?? throw new InvalidDataException($"Policy '{pol}' produced no summary."));
                    }
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true, prototype = "{{m.Name}}", workload = workloadName ?? "baseline", runs }));
                }
                else
                {
                    var mod = new {{m.Name}}Module(
                        projectRoot, policy, traceOut, seed, "offline_module",
                        false, null, scheduleOverride, inputStreamPath, workloadReportPath, workloadName, vpW, vpH,
                        soakCycles, soakSeconds, soakReportPath);
                    mod.RunHeadlessToCompletion();
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true, prototype = "{{m.Name}}", summary = mod.LastSummary, soakCyclesCompleted = mod.SoakCyclesCompleted }));
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[{{m.Name}}] Headless run failed: {ex.Message}");
                return 1;
            }
        }

        if (string.Equals(policy, "all", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("[{{m.Name}}] --policy all is only supported with --headless-run.");
            return GameHost.ExitInitOrConfigError;
        }

        LoadHostDefaults(projectRoot, hostOpts);
        string execSource = hostOpts.Headless ? "gamehost_headless" : "gamehost_windowed";
        var liveMod = new {{m.Name}}Module(
            projectRoot, policy, traceOut, seed, execSource, exitOnComplete, captures,
            scheduleOverride, inputStreamPath, workloadReportPath, workloadName, vpW, vpH,
            soakCycles, soakSeconds, soakReportPath);
        return GameHost.Run(liveMod, hostOpts);
    }

    private static string? ResolvePerPolicyWorkloadReportPath(string? basePath, string policy)
    {
        if (string.IsNullOrWhiteSpace(basePath)) return null;
        if (basePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            string dir = Path.GetDirectoryName(basePath) ?? ".";
            string stem = Path.GetFileNameWithoutExtension(basePath);
            return Path.Combine(dir, $"{stem}.{policy}.json");
        }
        return Path.Combine(basePath, $"{policy}.workload.json");
    }

    private static void LoadHostDefaults(string projectRoot, GameHostOptions opts)
    {
        string projJson = Path.Combine(projectRoot, "atlantis.project.json");
        if (File.Exists(projJson))
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(projJson));
            if (opts.SceneGuid == default && doc.RootElement.TryGetProperty("entrySceneGuid", out JsonElement sgEl) && AssetGuid.TryParse(sgEl.GetString(), out AssetGuid sg))
                opts.SceneGuid = sg;
        }
        if (string.IsNullOrWhiteSpace(opts.CatalogPath))
        {
            string pkgCat = Path.Combine(projectRoot, "cooked", "asset_catalog.txt");
            string devCat = Path.Combine(projectRoot, ".atlantis", "cooked", "asset_catalog.txt");
            opts.CatalogPath = File.Exists(pkgCat) ? pkgCat : devCat;
        }
        if (string.IsNullOrWhiteSpace(opts.ComponentsManifestPath))
        {
            string pkgComp = Path.Combine(projectRoot, "cooked", "scene_components_manifest.json");
            string devComp = Path.Combine(projectRoot, ".atlantis", "cooked", "scene_components_manifest.json");
            if (File.Exists(pkgComp)) opts.ComponentsManifestPath = pkgComp;
            else if (File.Exists(devComp)) opts.ComponentsManifestPath = devComp;
        }
        string localShaderManifest = Path.Combine(projectRoot, "shaders", "shader_manifest.json");
        if (string.IsNullOrWhiteSpace(opts.ShaderManifestPath) && File.Exists(localShaderManifest))
            opts.ShaderManifestPath = localShaderManifest;
        if (string.IsNullOrWhiteSpace(opts.SdkRoot) && File.Exists(localShaderManifest))
            opts.SdkRoot = projectRoot;
        string envArt = Path.Combine(projectRoot, "assets", "default_environment.aenv");
        string envMeta = Path.Combine(projectRoot, "assets", "default_environment.aenv.meta");
        if (string.IsNullOrWhiteSpace(opts.DefaultEnvironmentPath) && File.Exists(envArt) && File.Exists(envMeta))
        {
            opts.DefaultEnvironmentPath = envArt;
            opts.DefaultEnvironmentMetaPath = envMeta;
        }
    }

    private static bool TryParseSize(string text, out uint w, out uint h)
    {
        w = 0; h = 0;
        int sep = text.IndexOf('x');
        if (sep <= 0) sep = text.IndexOf('X');
        if (sep <= 0 || sep + 1 >= text.Length) return false;
        return uint.TryParse(text[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out w)
            && uint.TryParse(text[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out h);
    }

    private static bool TryParseCaptureSpec(string text, out ulong tick, out string outPath)
    {
        tick = 0; outPath = "";
        int sep = text.IndexOf(':');
        if (sep <= 0 || sep + 1 >= text.Length) return false;
        if (!ulong.TryParse(text[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out tick)) return false;
        outPath = text[(sep + 1)..];
        return !string.IsNullOrWhiteSpace(outPath);
    }

    private static string? FindProjectRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "atlantis.project.json"))
                    && File.Exists(Path.Combine(dir.FullName, "{{entrySceneRel}}".Replace('/', Path.DirectorySeparatorChar))))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
""";

    private static string BuildPathAGeneratedCs(PrototypeManifest m, string entrySceneRel) => $$"""
// Auto-generated by Atlantis.PrototypeBridge; do not edit manually (re-imports refresh Generated/ while preserving custom GameLogic/*.cs).
using Atlantis.Engine;

namespace {{m.Name}}.GameLogic;

[AtlantisComponent]
public partial struct ProtectedAnchorConfig
{
    public int SlotIndex;
}

[AtlantisComponent]
public partial struct WritableNodeConfig
{
    public int SlotIndex;
}

public static class {{m.Name}}GeneratedMetadata
{
    public const string PrototypeName = "{{m.Name}}";
    public const int TickRateHz = {{m.TickRateHz}};
    public const ulong TotalTicks = {{m.TotalTicks}}UL;
    public const string EntrySceneRelativePath = "{{entrySceneRel}}";
    public const string EntrySceneGuid = "{{m.Scene.EntrySceneGuid}}";
}
""";

    private static string BuildPathASimulationScaffoldCs(PrototypeManifest m, string entrySceneRel) => $$"""
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Rules.Core;

namespace {{m.Name}}.GameLogic;

// Scaffold generated from Three.js prototype '{{m.Name}}' ({{m.SimulationEntry}}). Port pure simulation logic here and verify via verify-parity.
public static class {{m.Name}}Simulation
{
    public const string PrototypeName = "{{m.Name}}";
    public const int TickRateHz = {{m.TickRateHz}};
    public const ulong TotalTicks = {{m.TotalTicks}}UL;
    public const string EntrySceneRelativePath = "{{entrySceneRel}}";

    public static string RunPolicyAndWriteTrace(string projectDir, string policy, string traceOutPath, ulong seed = 20270101UL)
    {
        string schedPath = Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json");
        string protPath = Path.Combine(projectDir, "gameplay", "protection", "baseline.protection.json");
        string scenePath = Path.Combine(projectDir, EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(schedPath);
        _ = RuleDocumentCodec.LoadProtection(protPath);
        string schedSha = BehaviorIrEngine.Sha256FileUtf8LfNoBom(schedPath);
        string protSha = BehaviorIrEngine.Sha256FileUtf8LfNoBom(protPath);
        string sceneSha = BehaviorIrEngine.Sha256FileUtf8LfNoBom(scenePath);

        // Placeholder scaffold checkpoint; replace with ported fixed-step simulation matching {{m.SimulationEntry}}.
        var counters = new Dictionary<string, long>(StringComparer.Ordinal) { ["activated"] = sched.Items.Count };
        string stateDigest = Sha256Hex(Encoding.UTF8.GetBytes($"t={TotalTicks}|activated={sched.Items.Count}"));
        string finalDigest = Sha256Hex(Encoding.UTF8.GetBytes($"{TotalTicks}:{stateDigest}\n"));
        var doc = new
        {
            schema = "atlantis.parity_trace/1",
            prototypeName = PrototypeName,
            policy,
            tickRateHz = TickRateHz,
            totalTicks = TotalTicks,
            seed,
            scheduleSha256 = schedSha,
            protectionSha256 = protSha,
            sceneSha256 = sceneSha,
            checkpoints = new[] { new { tick = TotalTicks, stateDigest, counters, entities = Array.Empty<object>() } },
            finalDigest,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(traceOutPath))!);
        File.WriteAllText(traceOutPath, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
        return finalDigest;
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
""";

    private static string BuildPathAModuleCs(PrototypeManifest m) => $$"""
using Atlantis.Engine;

namespace {{m.Name}}.GameLogic;

// User-owned Path A IGameModule for '{{m.Name}}'; preserved across import-prototype --overwrite (generated components live in Generated/{{m.Name}}Generated.cs).
public sealed class {{m.Name}}Module : IGameModule
{
    private ulong _tick;

    public void OnStart(IGameContext ctx)
    {
        _tick = 0;
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        _tick++;
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
    }

    public void OnShutdown(IGameContext context)
    {
    }
}
""";

    private static string BuildPathALauncherProgramCs(PrototypeManifest m, string entrySceneRel) => $$"""
using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using {{m.Name}}.GameLogic;

namespace {{m.Name}}.Launcher;

// Standalone zero-Authoring launcher for Path A prototype '{{m.Name}}' (Spec 0372 R1 / M9).
public static class Program
{
    public static int Main(string[] args)
    {
        bool headlessRun = false;
        string policy = "NoOp";
        string? traceOut = null;
        string? projectRoot = FindProjectRoot();

        var hostOpts = new GameHostOptions
        {
            ApplicationName = "{{m.Name}}",
            SdkRoot = Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT"),
            FixedDeltaTime = 1.0f / {{m.Name}}Simulation.TickRateHz,
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
        };

        for (int i = 0; i < args.Length; ++i)
        {
            string a = args[i];
            if (a == "--headless-run") headlessRun = true;
            else if (a == "--policy" && i + 1 < args.Length) policy = args[++i];
            else if (a == "--trace-out" && i + 1 < args.Length) traceOut = args[++i];
            else if (a == "--project-root" && i + 1 < args.Length) projectRoot = args[++i];
            else if (a == "--catalog" && i + 1 < args.Length) hostOpts.CatalogPath = args[++i];
            else if (a == "--scene-guid" && i + 1 < args.Length && AssetGuid.TryParse(args[++i], out AssetGuid sg)) hostOpts.SceneGuid = sg;
            else if (a == "--sdk-root" && i + 1 < args.Length) hostOpts.SdkRoot = args[++i];
            else if (a == "--shader-manifest" && i + 1 < args.Length) hostOpts.ShaderManifestPath = args[++i];
            else if (a == "--max-frames" && i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mf)) hostOpts.MaxFrames = mf;
            else if (a == "--no-validation") hostOpts.EnableValidationLayers = false;
            else
            {
                Console.Error.WriteLine($"Unknown or incomplete option: '{a}'");
                return GameHost.ExitInitOrConfigError;
            }
        }

        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
        {
            Console.Error.WriteLine("[{{m.Name}}] Project root containing atlantis.project.json not found.");
            return GameHost.ExitInitOrConfigError;
        }

        if (headlessRun)
        {
            string outFile = traceOut ?? Path.Combine(projectRoot, ".atlantis", "headless_traces", $"{policy}.trace.json");
            var res = {{m.Name}}Simulation.RunPolicyAndWriteTrace(projectRoot, policy, outFile);
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, prototype = "{{m.Name}}", policy, result = res }));
            return 0;
        }

        string projJson = Path.Combine(projectRoot, "atlantis.project.json");
        if (File.Exists(projJson))
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(projJson));
            if (hostOpts.SceneGuid == default && doc.RootElement.TryGetProperty("entrySceneGuid", out JsonElement sgEl) && AssetGuid.TryParse(sgEl.GetString(), out AssetGuid sg))
                hostOpts.SceneGuid = sg;
        }
        if (string.IsNullOrWhiteSpace(hostOpts.CatalogPath))
        {
            string pkgCat = Path.Combine(projectRoot, "cooked", "asset_catalog.txt");
            string devCat = Path.Combine(projectRoot, ".atlantis", "cooked", "asset_catalog.txt");
            hostOpts.CatalogPath = File.Exists(pkgCat) ? pkgCat : devCat;
        }
        return GameHost.Run(new {{m.Name}}Module(), hostOpts);
    }

    private static string? FindProjectRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "atlantis.project.json"))
                    && File.Exists(Path.Combine(dir.FullName, "{{entrySceneRel}}".Replace('/', Path.DirectorySeparatorChar))))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
""";

}

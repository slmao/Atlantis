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

        // Resolve and validate schedule, protection, glTF, optional simulation entry, optional Behavior IR, and all golden traces before staging writes.
        string schedPath, protPath, goldenDir, gltfPath;
        string? simPath = null, behaviorIrPath = null;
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

            string dstGoldenDir = Path.Combine(stagingDir, "gameplay", "parity", "golden_traces");
            Directory.CreateDirectory(dstGoldenDir);
            foreach (var (policy, srcTrace) in goldenTraces)
                PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dstGoldenDir, $"{policy}.trace.json"), ReadTextNoBom(srcTrace));

            // Emit entity_map.json, atlantis.scene_components/1, atlantis.project.json, GameLogic, and runnable Exe Launcher.
            EmitEntityMap(stagingDir, m);
            EmitSceneComponents(stagingDir, m, protection, behaviorIr);
            string projPath = EmitProjectJson(stagingDir, m, sceneOut.EntrySceneRelativePath);
            EmitGameLogicScaffold(stagingDir, m, sceneOut.EntrySceneRelativePath, behaviorIr is not null);
            EmitLauncherScaffold(stagingDir, m, sceneOut.EntrySceneRelativePath, behaviorIr is not null);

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
                behaviorIr?.TriggerZones.Count ?? 0));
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
                        ["InheritRotation"] = 0,
                        ["InheritScale"] = 0,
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

    private static string EmitProjectJson(string stagingDir, PrototypeManifest m, string entrySceneRel)
    {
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
        };
        string path = Path.Combine(stagingDir, "atlantis.project.json");
        PrototypeSceneIngestor.WriteUtf8Lf(path, JsonSerializer.Serialize(doc, IndentedJson) + "\n");
        return path;
    }

    private static void EmitGameLogicScaffold(string stagingDir, PrototypeManifest m, string entrySceneRel, bool useBehaviorIr)
    {
        string dir = Path.Combine(stagingDir, "src", "GameLogic");
        Directory.CreateDirectory(dir);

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

        string simCs = useBehaviorIr ? BuildBehaviorIrSimulationCs(m, entrySceneRel) : BuildPathASimulationScaffoldCs(m, entrySceneRel);
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}Simulation.cs"), simCs + "\n");

        string modCs = useBehaviorIr ? BuildBehaviorIrModuleCs(m) : BuildPathAModuleCs(m);
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}Module.cs"), modCs + "\n");
    }

    // Generates a runnable standalone Exe Launcher wired to GameLogic and staging required gameplay/scene files (Spec 0372 R1 / M9).
    private static void EmitLauncherScaffold(string stagingDir, PrototypeManifest m, string entrySceneRel, bool useBehaviorIr)
    {
        string dir = Path.Combine(stagingDir, "src", "Launcher");
        Directory.CreateDirectory(dir);

        string behaviorContentItem = useBehaviorIr
            ? """
    <Content Include="../../gameplay/behavior/behavior_ir.json"
             Link="gameplay/behavior/behavior_ir.json"
             CopyToOutputDirectory="Always"
             CopyToPublishDirectory="Always" />
"""
            : "";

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

        string programCs = useBehaviorIr ? BuildBehaviorIrLauncherProgramCs(m, entrySceneRel) : BuildPathALauncherProgramCs(m, entrySceneRel);
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, "Program.cs"), programCs + "\n");
    }

    private static string BuildBehaviorIrSimulationCs(PrototypeManifest m, string entrySceneRel) => $$"""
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

    public static BehaviorIrEngine CreateEngine(string projectDir, string policy)
    {
        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json"));
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(projectDir, BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        Dictionary<string, double[]> worldPos = BehaviorIrEngine.LoadWorldPositionsFromSceneTxt(
            Path.Combine(projectDir, EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        return new BehaviorIrEngine(ir, sched, worldPos, policy);
    }
}
""";

    private static string BuildBehaviorIrModuleCs(PrototypeManifest m) => $$"""
using System;
using System.Collections.Generic;
using System.IO;
using Atlantis.Engine;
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

// Native Atlantis IGameModule driving BehaviorIrEngine on OnStart/OnFixedTick/OnShutdown (Spec 0372 R1 / B1).
public sealed class {{m.Name}}Module : IGameModule
{
    private readonly string? _configuredProjectRoot;
    private readonly string _policy;
    private readonly string? _traceOutPath;
    private readonly ulong _seed;
    private readonly Queue<string> _pendingActions = new();
    private readonly List<BehaviorIrCheckpoint> _checkpoints = new(8);
    private string? _resolvedProjectRoot;
    private BehaviorIrEngine? _engine;
    private bool _traceWritten;

    public BehaviorIrEngine? Engine => _engine;
    public ulong Tick => _engine?.Tick ?? 0UL;
    public IReadOnlyDictionary<string, long>? Variables => _engine?.Variables;
    public BehaviorIrRunSummary? LastSummary { get; private set; }

    public {{m.Name}}Module() : this(null, "NoOp", null, BehaviorIrEngine.DefaultSeed)
    {
    }

    public {{m.Name}}Module(string? projectRoot, string policy = "NoOp", string? traceOutPath = null, ulong seed = BehaviorIrEngine.DefaultSeed)
    {
        _configuredProjectRoot = projectRoot;
        _policy = policy;
        _traceOutPath = traceOutPath;
        _seed = seed;
    }

    public void EnqueueAction(string actionId)
    {
        if (!string.IsNullOrWhiteSpace(actionId)) _pendingActions.Enqueue(actionId);
    }

    public void OnStart(IGameContext ctx)
    {
        _checkpoints.Clear();
        _pendingActions.Clear();
        _traceWritten = false;
        LastSummary = null;

        string root = ResolveProjectRoot(_configuredProjectRoot);
        _resolvedProjectRoot = root;
        _engine = {{m.Name}}Simulation.CreateEngine(root, _policy);
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_engine is null)
            throw new InvalidOperationException("{{m.Name}}Module.OnFixedTick called before OnStart.");
        if (_engine.Tick >= _engine.Document.TotalTicks) return;

        string? manualAction = _pendingActions.Count > 0 ? _pendingActions.Dequeue() : null;
        _engine.StepTick(manualAction);

        ulong t = _engine.Tick;
        if (t % _engine.Document.CheckpointIntervalTicks == 0UL || t == _engine.Document.TotalTicks)
            _checkpoints.Add(_engine.CaptureCheckpoint());

        if (t == _engine.Document.TotalTicks)
            FinalizeSummaryAndTrace();
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
    }

    public void OnShutdown(IGameContext context)
    {
        if (_engine is not null && LastSummary is null)
            FinalizeSummaryAndTrace();
        _pendingActions.Clear();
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
                _seed);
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

// Standalone zero-Authoring launcher driving {{m.Name}}Module via GameHost or deterministic --headless-run (Spec 0372 R1 / M9).
public static class Program
{
    public static int Main(string[] args)
    {
        bool headlessRun = false;
        string policy = "NoOp";
        string? traceOut = null;
        string? projectRoot = FindProjectRoot();
        ulong seed = {{m.Name}}Simulation.DefaultSeed;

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
            else if (a == "--seed" && i + 1 < args.Length && ulong.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong s)) seed = s;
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
                    var mod = new {{m.Name}}Module(projectRoot, policy, traceOut, seed);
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
        return GameHost.Run(new {{m.Name}}Module(projectRoot, policy, traceOut, seed), hostOpts);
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

// Native Atlantis IGameModule scaffold for '{{m.Name}}' (zero *.Authoring or Atlantis.PrototypeBridge dependencies).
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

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

// Atomically validates a Three.js prototype bundle and scaffolds a native Atlantis C# project (Spec 0367 R3 / ADR 0399 D2).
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

        // Resolve and validate schedule, protection, optional simulation entry, optional Behavior IR, and all golden traces before staging writes.
        string schedPath, protPath, goldenDir;
        string? simPath = null, behaviorIrPath = null;
        try
        {
            schedPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.Rules.SchedulePath, "rules.schedulePath");
            protPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.Rules.ProtectionPath, "rules.protectionPath");
            goldenDir = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.GoldenTraceDir, "goldenTraceDir");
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
        if (behaviorIrPath is not null)
        {
            try
            {
                behaviorIr = BehaviorIrCodec.Load(behaviorIrPath);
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

        string schedLfSha = Sha256FileUtf8Lf(schedPath);
        string protLfSha = Sha256FileUtf8Lf(protPath);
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
            if (!string.Equals(td.ScheduleSha256, schedule.Sha256Hex, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(td.ScheduleSha256, schedLfSha, StringComparison.OrdinalIgnoreCase))
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_TRACE_PROVENANCE", $"Trace '{policy}' scheduleSha256 does not match '{m.Rules.SchedulePath}'.");
            if (!string.Equals(td.ProtectionSha256, protection.Sha256Hex, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(td.ProtectionSha256, protLfSha, StringComparison.OrdinalIgnoreCase))
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_TRACE_PROVENANCE", $"Trace '{policy}' protectionSha256 does not match '{m.Rules.ProtectionPath}'.");
            goldenTraces.Add((policy, tPath));
        }

        // Stage complete native Atlantis project into a sibling temp directory before atomic commit.
        string parentDir = Path.GetDirectoryName(outDir) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(parentDir);
        string stagingDir = Path.Combine(parentDir, $".{Path.GetFileName(outDir)}.staging_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        try
        {
            var sceneRes = PrototypeSceneIngestor.Ingest(protoDir, m, stagingDir, options.GltfImporterExe);
            if (!sceneRes.Ok) return WorkspaceResult<PrototypeImportReport>.Fail(sceneRes.Code, sceneRes.Message, sceneRes.FieldPath);
            IngestedSceneOutput sceneOut = sceneRes.Data!;

            // Copy validated rules, optional Behavior IR, and golden traces with canonical LF endings for cross-OS determinism.
            string dstSched = Path.Combine(stagingDir, "gameplay", "schedules", "baseline.schedule.json");
            string dstProt = Path.Combine(stagingDir, "gameplay", "protection", "baseline.protection.json");
            PrototypeSceneIngestor.WriteUtf8Lf(dstSched, File.ReadAllText(schedPath, Encoding.UTF8));
            PrototypeSceneIngestor.WriteUtf8Lf(dstProt, File.ReadAllText(protPath, Encoding.UTF8));

            if (behaviorIrPath is not null)
            {
                string dstIr = Path.Combine(stagingDir, "gameplay", "behavior", "behavior_ir.json");
                PrototypeSceneIngestor.WriteUtf8Lf(dstIr, File.ReadAllText(behaviorIrPath, Encoding.UTF8));
            }

            string dstGoldenDir = Path.Combine(stagingDir, "gameplay", "parity", "golden_traces");
            Directory.CreateDirectory(dstGoldenDir);
            foreach (var (policy, srcTrace) in goldenTraces)
                PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dstGoldenDir, $"{policy}.trace.json"), File.ReadAllText(srcTrace, Encoding.UTF8));

            // Emit entity_map.json and atlantis.scene_components/1 sidecar (including Atlantis.Engine.TriggerBox for Path B).
            EmitEntityMap(stagingDir, m);
            EmitSceneComponents(stagingDir, m, protection, behaviorIr);

            // Emit atlantis.project.json and buildable zero-Authoring C# GameLogic project.
            string projPath = EmitProjectJson(stagingDir, m, sceneOut.EntrySceneRelativePath);
            EmitGameLogicScaffold(stagingDir, m, sceneOut.EntrySceneRelativePath, behaviorIr is not null);

            string projSha = PrototypeContractCodec.Sha256File(projPath);

            if (Directory.Exists(outDir))
                Directory.Delete(outDir, recursive: true);
            Directory.Move(stagingDir, outDir);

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
                behaviorIr is null ? null : Sha256FileUtf8Lf(behaviorIrPath!),
                behaviorIr?.TriggerZones.Count ?? 0));
        }
        finally
        {
            if (Directory.Exists(stagingDir))
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    private static string Sha256FileUtf8Lf(string path) =>
        PrototypeContractCodec.Sha256Hex(Encoding.UTF8.GetBytes(File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n")));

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
                launcherProject = $"src/GameLogic/{m.Name}.GameLogic.csproj",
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
  </ItemGroup>

</Project>
""";
        // Unique <Name>.GameLogic.csproj filename avoids $(MSBuildProjectName) obj/bin collisions under parallel AtlantisCSharpBuildRoot builds.
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}.GameLogic.csproj"), csproj + "\n");

        string simCs = useBehaviorIr ? BuildBehaviorIrSimulationCs(m, entrySceneRel) : BuildPathASimulationScaffoldCs(m, entrySceneRel);
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}Simulation.cs"), simCs + "\n");

        string modCs = $$"""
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

// Native Atlantis IGameModule for '{{m.Name}}' (zero *.Authoring or Atlantis.PrototypeBridge dependencies).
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
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}Module.cs"), modCs + "\n");
    }

    private static string BuildBehaviorIrSimulationCs(PrototypeManifest m, string entrySceneRel) => $$"""
using System.Collections.Generic;
using System.IO;
using Atlantis.Rules.Core;

namespace {{m.Name}}.GameLogic;

// Zero-translation simulation generated from '{{m.Name}}' declarative Behavior IR (Spec 0368 / ADR 0400).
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
        ulong seed = DefaultSeed) =>
        BehaviorIrEngine.RunPolicyAndWriteTrace(
            projectDir, PrototypeName, EntrySceneRelativePath, BehaviorIrRelativePath, policy, traceOutPath, seed);

    public static IReadOnlyList<BehaviorIrRunSummary> RunAllPoliciesAndWriteTraces(
        string projectDir,
        string outDir,
        ulong seed = DefaultSeed) =>
        BehaviorIrEngine.RunAllPoliciesAndWriteTraces(
            projectDir, PrototypeName, EntrySceneRelativePath, BehaviorIrRelativePath, outDir, seed);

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
        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json"));
        RuleProtectionDocument prot = RuleDocumentCodec.LoadProtection(Path.Combine(projectDir, "gameplay", "protection", "baseline.protection.json"));
        string sceneSha = Sha256Hex(File.ReadAllBytes(Path.Combine(projectDir, EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar))));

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
            scheduleSha256 = sched.Sha256Hex,
            protectionSha256 = prot.Sha256Hex,
            sceneSha256 = sceneSha,
            checkpoints = new[] { new { tick = TotalTicks, stateDigest, counters, entities = Array.Empty<object>() } },
            finalDigest,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(traceOutPath))!);
        File.WriteAllText(traceOutPath, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }) + "\n", Encoding.UTF8);
        return finalDigest;
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
""";
}

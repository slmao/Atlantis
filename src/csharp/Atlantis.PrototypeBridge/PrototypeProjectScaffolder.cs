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

        // Resolve and validate schedule, protection, simulation entry, and all golden traces before staging any writes.
        string schedPath, protPath, goldenDir, simPath;
        try
        {
            schedPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.Rules.SchedulePath, "rules.schedulePath");
            protPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.Rules.ProtectionPath, "rules.protectionPath");
            goldenDir = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.GoldenTraceDir, "goldenTraceDir");
            simPath = PrototypeContractCodec.ResolveSafeChildPath(protoDir, m.SimulationEntry, "simulationEntry");
        }
        catch (ContractException ex)
        {
            return WorkspaceResult<PrototypeImportReport>.Fail(ex.Code, ex.Message, ex.FieldPath);
        }

        if (!File.Exists(schedPath)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_SCHEDULE_NOT_FOUND", $"Schedule file not found: '{m.Rules.SchedulePath}'.", "rules.schedulePath");
        if (!File.Exists(protPath)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_PROTECTION_NOT_FOUND", $"Protection file not found: '{m.Rules.ProtectionPath}'.", "rules.protectionPath");
        if (!File.Exists(simPath)) return WorkspaceResult<PrototypeImportReport>.Fail("PB_SIM_NOT_FOUND", $"Simulation entry not found: '{m.SimulationEntry}'.", "simulationEntry");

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
            if (!string.Equals(td.ScheduleSha256, schedule.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                return WorkspaceResult<PrototypeImportReport>.Fail("PB_TRACE_PROVENANCE", $"Trace '{policy}' scheduleSha256 does not match '{m.Rules.SchedulePath}'.");
            if (!string.Equals(td.ProtectionSha256, protection.Sha256Hex, StringComparison.OrdinalIgnoreCase))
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

            // Copy validated rules and golden traces verbatim (preserving SHA-256 provenance).
            string dstSched = Path.Combine(stagingDir, "gameplay", "schedules", "baseline.schedule.json");
            string dstProt = Path.Combine(stagingDir, "gameplay", "protection", "baseline.protection.json");
            Directory.CreateDirectory(Path.GetDirectoryName(dstSched)!);
            Directory.CreateDirectory(Path.GetDirectoryName(dstProt)!);
            File.Copy(schedPath, dstSched, overwrite: true);
            File.Copy(protPath, dstProt, overwrite: true);

            string dstGoldenDir = Path.Combine(stagingDir, "gameplay", "parity", "golden_traces");
            Directory.CreateDirectory(dstGoldenDir);
            foreach (var (policy, srcTrace) in goldenTraces)
                File.Copy(srcTrace, Path.Combine(dstGoldenDir, $"{policy}.trace.json"), overwrite: true);

            // Emit entity_map.json and atlantis.scene_components/1 sidecar.
            EmitEntityMap(stagingDir, m);
            EmitSceneComponents(stagingDir, m, protection);

            // Emit atlantis.project.json and buildable zero-Authoring C# GameLogic scaffold.
            string projPath = EmitProjectJson(stagingDir, m, sceneOut.EntrySceneRelativePath);
            EmitGameLogicScaffold(stagingDir, m, sceneOut.EntrySceneRelativePath);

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
                schedule.Sha256Hex,
                protection.Sha256Hex));
        }
        finally
        {
            if (Directory.Exists(stagingDir))
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    private static void EmitEntityMap(string stagingDir, PrototypeManifest m)
    {
        var doc = new
        {
            schema = "atlantis.prototype_entity_map/1",
            prototypeName = m.Name,
            sceneGuid = m.Scene.EntrySceneGuid,
            simulationEntry = m.SimulationEntry,
            bindings = m.EntityBindings.OrderBy(static b => b.NodeName, StringComparer.Ordinal).ToArray(),
        };
        PrototypeSceneIngestor.WriteUtf8Lf(
            Path.Combine(stagingDir, "gameplay", "parity", "entity_map.json"),
            JsonSerializer.Serialize(doc, IndentedJson) + "\n");
    }

    private static void EmitSceneComponents(string stagingDir, PrototypeManifest m, RuleProtectionDocument prot)
    {
        var entities = new List<object>();
        int pIdx = 0;
        foreach (RuleProtectedEntity pe in prot.ProtectedEntities.OrderBy(static x => x.EntityGuid, StringComparer.Ordinal))
        {
            entities.Add(new
            {
                entity = pe.EntityGuid,
                components = new[]
                {
                    new { type = $"{m.Name}.GameLogic.ProtectedAnchorConfig", fields = new { SlotIndex = pIdx++ } },
                },
            });
        }
        int wIdx = 0;
        foreach (RuleWritableEntity we in prot.WritableEntities.OrderBy(static x => x.EntityGuid, StringComparer.Ordinal))
        {
            entities.Add(new
            {
                entity = we.EntityGuid,
                components = new[]
                {
                    new { type = $"{m.Name}.GameLogic.WritableNodeConfig", fields = new { SlotIndex = wIdx++ } },
                },
            });
        }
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

    private static void EmitGameLogicScaffold(string stagingDir, PrototypeManifest m, string entrySceneRel)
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

        string simCs = $$"""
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
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dir, $"{m.Name}Module.cs"), modCs + "\n");
    }
}

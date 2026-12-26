using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Vfx.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        string? sessionPath = null;
        string? dirPath = null;
        string? filePath = null;
        string? outPath = null;
        string? docId = null;
        string? template = null;
        string? requestId = null;
        string? proposalId = null;
        string? transactionId = null;
        string? opsJson = null;
        string? emitterId = null;
        string? field = null;
        string? runtimePath = null;
        string? captureDir = null;
        string? ticksCsv = null;
        string? renderPath = null;
        string? catalogPath = null;
        string? cookedCatalogPath = null;
        string? isolatedPackageDir = null;
        string? tier = null;
        uint? seedOverride = null;
        double? value = null;
        int expectedRev = 1;
        int maxTick = 72;
        bool accept = false;
        bool allowWrites = false;
        bool allowSave = false;

        for (int i = 1; i < args.Length; ++i)
        {
            string a = args[i];
            if (a == "--session" && i + 1 < args.Length) sessionPath = args[++i];
            else if (a == "--dir" && i + 1 < args.Length) dirPath = args[++i];
            else if (a == "--file" && i + 1 < args.Length) filePath = args[++i];
            else if (a == "--out" && i + 1 < args.Length) outPath = args[++i];
            else if (a == "--doc" && i + 1 < args.Length) docId = args[++i];
            else if (a == "--template" && i + 1 < args.Length) template = args[++i];
            else if (a == "--request-id" && i + 1 < args.Length) requestId = args[++i];
            else if (a == "--proposal-id" && i + 1 < args.Length) proposalId = args[++i];
            else if (a == "--tx-id" && i + 1 < args.Length) transactionId = args[++i];
            else if (a == "--ops" && i + 1 < args.Length) opsJson = args[++i];
            else if (a == "--emitter" && i + 1 < args.Length) emitterId = args[++i];
            else if (a == "--field" && i + 1 < args.Length) field = args[++i];
            else if (a == "--runtime" && i + 1 < args.Length) runtimePath = args[++i];
            else if (a == "--capture-dir" && i + 1 < args.Length) captureDir = args[++i];
            else if (a == "--ticks" && i + 1 < args.Length) ticksCsv = args[++i];
            else if (a == "--render-path" && i + 1 < args.Length) renderPath = args[++i];
            else if (a == "--catalog" && i + 1 < args.Length) catalogPath = args[++i];
            else if (a == "--cooked-catalog" && i + 1 < args.Length) cookedCatalogPath = args[++i];
            else if (a == "--isolated-package" && i + 1 < args.Length) isolatedPackageDir = args[++i];
            else if (a == "--tier" && i + 1 < args.Length) tier = args[++i];
            else if (a == "--seed" && i + 1 < args.Length && uint.TryParse(args[++i], out uint sd)) seedOverride = sd;
            else if (a == "--value" && i + 1 < args.Length && double.TryParse(args[++i], out double v)) value = v;
            else if (a == "--expected-rev" && i + 1 < args.Length && int.TryParse(args[++i], out int r)) expectedRev = r;
            else if (a == "--max-tick" && i + 1 < args.Length && int.TryParse(args[++i], out int t)) maxTick = t;
            else if (a == "--accept") accept = true;
            else if (a == "--allow-writes") allowWrites = true;
            else if (a == "--allow-save") allowSave = true;
        }

        try
        {
            if (command == "compile")
            {
                return RunCompile(filePath, template, outPath);
            }
            if (command == "batch-verify")
            {
                return RunBatchVerify(dirPath, filePath, outPath, (uint)Math.Max(0, maxTick));
            }
            if (command == "release-audit")
            {
                return RunReleaseAudit(dirPath, catalogPath, outPath, (uint)Math.Max(0, maxTick), tier ?? "desktop");
            }
            if (command == "validate" && !string.IsNullOrWhiteSpace(dirPath) && string.IsNullOrWhiteSpace(sessionPath) &&
                string.IsNullOrWhiteSpace(filePath) && string.IsNullOrWhiteSpace(docId))
            {
                return RunValidateDirectory(dirPath, catalogPath, cookedCatalogPath, (uint)Math.Max(0, maxTick), tier ?? "desktop");
            }
            if (command == "package")
            {
                return RunPackage(dirPath, outPath, catalogPath, cookedCatalogPath, (uint)Math.Max(0, maxTick), tier ?? "desktop");
            }
            if (command == "release-check")
            {
                return RunReleaseCheck(isolatedPackageDir, dirPath, catalogPath, cookedCatalogPath, outPath, (uint)Math.Max(0, maxTick), tier ?? "desktop");
            }
            if (command == "preview-vulkan")
            {
                return RunPreviewVulkan(filePath, template, runtimePath, captureDir, ticksCsv, seedOverride, renderPath, dirPath, catalogPath);
            }

            if (!string.IsNullOrWhiteSpace(sessionPath))
            {
                VfxSessionDiscovery disc = VfxAuthoringServer.LoadDiscoveryFile(sessionPath);
                using var client = new VfxAuthoringClient(disc);
                return DispatchOverClient(client, command, docId, template, expectedRev, requestId, proposalId, transactionId,
                    opsJson, emitterId, field, value, maxTick, accept, outPath);
            }

            // Local headless session (directory or single file or template).
            var session = new VfxAuthoringSession
            {
                Policy = new VfxSessionPolicy { AllowAiDraftWrites = allowWrites, AllowAiDiskSave = allowSave },
            };
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            {
                session.OpenFile(filePath);
            }
            else if (!string.IsNullOrWhiteSpace(dirPath) && Directory.Exists(dirPath))
            {
                foreach (string f in Directory.GetFiles(dirPath, "*.vfx.json", SearchOption.AllDirectories)
                             .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
                {
                    session.OpenFile(f);
                }
            }
            if (session.DocumentIds.Count == 0 && command != "create")
            {
                session.CreateFromTemplate(template ?? "impact_metal", docId);
            }

            using var server = new VfxAuthoringServer(session, projectRoot: dirPath);
            using var localClient = new VfxAuthoringClient(server.Discovery);
            return DispatchOverClient(localClient, command, docId, template, expectedRev, requestId, proposalId, transactionId,
                opsJson, emitterId, field, value, maxTick, accept, outPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"atlantis-vfx-cli error: {ex.Message}");
            return 2;
        }
    }

    private static int RunCompile(string? filePath, string? template, string? outPath)
    {
        VfxEffectDocument doc = !string.IsNullOrWhiteSpace(filePath)
            ? VfxEffectDocument.Deserialize(File.ReadAllText(filePath, Encoding.UTF8))
            : VfxEffectDocument.CreateFromTemplate(template ?? "impact_metal");

        VfxCompileResult result = VfxBinaryCompiler.Compile(doc);
        if (!result.IsOk || result.AvfxBytes is null)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, diagnostics = result.Diagnostics }));
            return 1;
        }
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(outPath, result.AvfxBytes);
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            documentId = doc.Id,
            semanticHash = result.SemanticHash,
            avfxBytes = result.AvfxBytes.Length,
            outputPath = outPath,
        }));
        return 0;
    }

    private static int RunBatchVerify(string? dirPath, string? filePath, string? outPath, uint maxTick)
    {
        VfxBatchVerificationReport report;
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            report = VfxBatchVerifier.VerifyFiles([filePath], maxTick);
        }
        else if (!string.IsNullOrWhiteSpace(dirPath))
        {
            report = VfxBatchVerifier.VerifyDirectory(dirPath, maxTick);
        }
        else
        {
            throw new ArgumentException("batch-verify requires --dir <dir> or --file <file.vfx.json>.");
        }

        string json = VfxBatchVerifier.SerializeReport(report);
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(outPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        Console.WriteLine(json);
        return report.Passed ? 0 : 1;
    }

    private static int RunReleaseAudit(string? dirPath, string? catalogPath, string? outPath, uint maxTick, string targetTier)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
        {
            throw new ArgumentException("release-audit requires --dir <vfxDir> [--catalog <asset_catalog.txt>] [--tier desktop|mobile].");
        }
        VfxReleaseAuditReport report = VfxReleaseAuditor.RunReleaseAudit(dirPath, catalogPath, maxTick, targetTier);
        string json = VfxReleaseAuditor.SerializeReport(report);
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(outPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        Console.WriteLine(json);
        return report.Passed ? 0 : 1;
    }

    private static int RunValidateDirectory(
        string dirPath,
        string? catalogPath,
        string? cookedCatalogPath,
        uint maxTick,
        string targetTier)
    {
        VfxDirectoryValidationResult res = VfxPackageBuilder.ValidateDirectory(
            dirPath, catalogPath, cookedCatalogPath, maxTick, targetTier);
        Console.WriteLine(VfxPackageBuilder.SerializeCompact(res));
        return res.Ok ? 0 : 1;
    }

    private static int RunPackage(
        string? dirPath,
        string? outDir,
        string? catalogPath,
        string? cookedCatalogPath,
        uint maxTick,
        string targetTier)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || string.IsNullOrWhiteSpace(outDir))
        {
            throw new ArgumentException("package requires --dir <projectOrVfxDir> --out <packageDir> [--catalog <path>] [--cooked-catalog <path>] [--tier desktop|mobile].");
        }
        VfxPackageBuildResult res = VfxPackageBuilder.BuildPackage(
            dirPath, outDir, catalogPath, cookedCatalogPath, maxTick, targetTier);
        Console.WriteLine(VfxPackageBuilder.SerializeCompact(new
        {
            ok = res.Ok,
            outputDirectory = res.OutputDirectory,
            targetTier = res.TargetTier,
            manifestPath = res.ManifestPath,
            dependenciesManifestPath = res.DependenciesManifestPath,
            dependencyDigest = res.DependencyDigest,
            effectCount = res.Manifest?.Effects.Count ?? 0,
            meshDependencyCount = res.Dependencies?.MeshDependencyCount ?? 0,
            textureSlotDependencyCount = res.Dependencies?.TextureSlotDependencyCount ?? 0,
            errors = res.Errors,
            warnings = res.Warnings,
        }));
        return res.Ok ? 0 : 1;
    }

    private static int RunReleaseCheck(
        string? isolatedPackageDir,
        string? dirPath,
        string? catalogPath,
        string? cookedCatalogPath,
        string? outPath,
        uint maxTick,
        string targetTier)
    {
        VfxReleaseCheckReport report;
        if (!string.IsNullOrWhiteSpace(isolatedPackageDir))
        {
            report = VfxPackageBuilder.VerifyIsolatedPackage(isolatedPackageDir, targetTier, cookedCatalogPath);
        }
        else if (!string.IsNullOrWhiteSpace(dirPath))
        {
            report = VfxPackageBuilder.VerifyDirectoryRelease(dirPath, catalogPath, cookedCatalogPath, maxTick, targetTier);
        }
        else
        {
            throw new ArgumentException("release-check requires --isolated-package <pkgDir> or --dir <projectOrVfxDir> [--cooked-catalog <path>] [--tier desktop|mobile].");
        }

        if (!string.IsNullOrWhiteSpace(outPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(outPath, VfxPackageBuilder.SerializeIndented(report), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        Console.WriteLine(VfxPackageBuilder.SerializeCompact(report));
        return report.Ok ? 0 : 1;
    }

    private static int RunPreviewVulkan(
        string? filePath,
        string? template,
        string? runtimePath,
        string? captureDir,
        string? ticksCsv,
        uint? seedOverride,
        string? renderPath,
        string? projectDir,
        string? catalogPath)
    {
        VfxEffectDocument doc = !string.IsNullOrWhiteSpace(filePath)
            ? VfxEffectDocument.Deserialize(File.ReadAllText(filePath, Encoding.UTF8))
            : VfxEffectDocument.CreateFromTemplate(template ?? "firework_burst");

        string? resolvedProjectRoot = !string.IsNullOrWhiteSpace(projectDir) && Directory.Exists(projectDir)
            ? Path.GetFullPath(projectDir)
            : InferProjectRootFromVfxFile(filePath);
        string? resolvedCatalog = !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath)
            ? Path.GetFullPath(catalogPath)
            : (resolvedProjectRoot is not null && File.Exists(Path.Combine(resolvedProjectRoot, "assets", "asset_catalog.txt"))
                ? Path.Combine(resolvedProjectRoot, "assets", "asset_catalog.txt")
                : null);

        int[]? ticks = null;
        if (!string.IsNullOrWhiteSpace(ticksCsv))
        {
            ticks = ticksCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static s => int.Parse(s))
                .ToArray();
        }

        VfxVulkanPreviewLaunchResult res = VfxRuntimePreviewLauncher.LaunchPreview(
            doc,
            runtimeExecutable: runtimePath,
            captureDir: captureDir,
            captureTicks: ticks,
            seed: seedOverride,
            renderPath: renderPath,
            projectRoot: resolvedProjectRoot,
            catalogPath: resolvedCatalog);

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = res.Ok,
            message = res.Message,
            avfxPath = res.AvfxPath,
            runtimeExecutable = res.RuntimeExecutable,
            exitCode = res.ExitCode,
        }));
        return res.Ok ? 0 : 1;
    }

    private static string? InferProjectRootFromVfxFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        DirectoryInfo? dir = new FileInfo(Path.GetFullPath(filePath)).Directory;
        for (int i = 0; dir is not null && i < 6; ++i, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "atlantis.project.json")) ||
                Directory.Exists(Path.Combine(dir.FullName, "assets")))
            {
                return dir.FullName;
            }
        }
        return null;
    }

    private static int DispatchOverClient(
        VfxAuthoringClient client,
        string command,
        string? docId,
        string? template,
        int expectedRev,
        string? requestId,
        string? proposalId,
        string? transactionId,
        string? opsJson,
        string? emitterId,
        string? field,
        double? value,
        int maxTick,
        bool accept,
        string? outPath)
    {
        string wireMethod = command switch
        {
            "describe" => "vfx.describe",
            "create" => "vfx.create",
            "validate" => "vfx.validate",
            "propose" => "vfx.propose",
            "preview" => "vfx.preview",
            "review" => "vfx.review",
            "history" => "vfx.history",
            "save" => "vfx.save",
            _ => throw new ArgumentException($"Unknown command '{command}'."),
        };

        string response = client.CallRaw(wireMethod, w =>
        {
            if (!string.IsNullOrWhiteSpace(docId)) w.WriteString("documentId", docId);
            if (!string.IsNullOrWhiteSpace(template)) w.WriteString("template", template);
            if (wireMethod == "vfx.propose")
            {
                w.WriteNumber("expectedRevision", expectedRev);
                w.WriteString("requestId", requestId ?? $"cli-{Guid.NewGuid():N}"[..16]);
                if (!string.IsNullOrWhiteSpace(opsJson))
                {
                    using JsonDocument parsed = JsonDocument.Parse(opsJson);
                    w.WritePropertyName("ops");
                    parsed.RootElement.WriteTo(w);
                }
                else if (!string.IsNullOrWhiteSpace(emitterId) && !string.IsNullOrWhiteSpace(field) && value.HasValue)
                {
                    w.WritePropertyName("ops");
                    w.WriteStartArray();
                    w.WriteStartObject();
                    w.WriteString("op", "set");
                    w.WriteString("emitterId", emitterId);
                    w.WriteString("field", field);
                    w.WriteNumber("value", value.Value);
                    w.WriteEndObject();
                    w.WriteEndArray();
                }
            }
            else if (wireMethod == "vfx.preview")
            {
                w.WriteNumber("maxTick", maxTick);
            }
            else if (wireMethod == "vfx.review")
            {
                if (!string.IsNullOrWhiteSpace(proposalId)) w.WriteString("proposalId", proposalId);
                w.WriteBoolean("accept", accept);
            }
            else if (wireMethod == "vfx.history" && !string.IsNullOrWhiteSpace(transactionId))
            {
                w.WriteString("action", "selectiveUndo");
                w.WriteString("transactionId", transactionId);
            }
            else if (wireMethod == "vfx.save" && !string.IsNullOrWhiteSpace(outPath))
            {
                w.WriteString("path", outPath);
            }
        });

        Console.WriteLine(response);
        using JsonDocument respDoc = JsonDocument.Parse(response);
        bool ok = respDoc.RootElement.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
        return ok ? 0 : 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Atlantis VFX CLI (Spec 0291-0296, 0310)");
        Console.WriteLine("Commands: describe | create | validate | package | release-check | propose | preview | review | history | compile | batch-verify | release-audit | preview-vulkan | save");
        Console.WriteLine("Options:  --session <vfx-session.json> | --dir <dir> | --file <file.vfx.json> | --isolated-package <pkgDir> | --catalog <asset_catalog.txt> | --cooked-catalog <cooked/asset_catalog.txt>");
        Console.WriteLine("          --doc <id> --template <impact_metal|muzzle_flash|smoke_column|fire_loop|ribbon_trail|firework_burst|arcane_vortex|debris_shatter|gpu_ember_storm|custom_mesh_barrage|blank>");
        Console.WriteLine("          --emitter <id> --field <name> --value <num> --ops <json> --expected-rev <n> --request-id <id>");
        Console.WriteLine("          --proposal-id <id> --accept --max-tick <n> --out <path> --allow-writes --allow-save");
        Console.WriteLine("          --runtime <atlantis_runtime.exe> --capture-dir <dir> --ticks <t0,t1,...> --seed <u32> --render-path <forward|deferred> --tier <desktop|mobile>");
    }
}

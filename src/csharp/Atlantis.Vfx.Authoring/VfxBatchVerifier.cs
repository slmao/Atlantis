using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Atlantis.Vfx.Authoring;

public sealed record VfxBatchAssetResult(
    string FilePath,
    string DocumentId,
    bool Passed,
    int AvfxBytes,
    string? AvfxSha256,
    int EmitterCount,
    int SubEmitterRuleCount,
    int PeakLiveParticles,
    long CumulativeParticleTicks,
    ulong TotalSubEmitterSpawns,
    uint TotalSpawnRejected,
    int ErrorCount,
    int WarningCount,
    IReadOnlyList<string> Messages,
    ulong TotalCollisions = 0UL,
    int MeshEmitterCount = 0);

public sealed record VfxBatchVerificationReport(
    string Schema,
    bool Passed,
    int TotalAssets,
    int PassedAssets,
    int FailedAssets,
    uint MaxTick,
    IReadOnlyList<VfxBatchAssetResult> Assets);

// Windowless deterministic batch verifier for CI & CLI (Spec 0289 R4 / ADR 0326 D3). Zero NuGet dependencies.
public static class VfxBatchVerifier
{
    public const string ReportSchema = "atlantis.vfx_verification_report/1";

    private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static VfxBatchVerificationReport VerifyDirectory(
        string directoryPath,
        uint maxTick = 72u,
        uint? mobileParticleTickBudget = null)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            throw new DirectoryNotFoundException($"VFX directory not found: '{directoryPath}'.");
        }
        string[] files = Directory.GetFiles(directoryPath, "*.vfx.json", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return VerifyFiles(files, maxTick, mobileParticleTickBudget);
    }

    public static VfxBatchVerificationReport VerifyFiles(
        IEnumerable<string> filePaths,
        uint maxTick = 72u,
        uint? mobileParticleTickBudget = null)
    {
        var results = new List<VfxBatchAssetResult>();
        int[] keyframes = [0, 6, 10, 18, 26, 36, 44, 54, (int)Math.Min(maxTick, 72u)];

        foreach (string path in filePaths)
        {
            string full = Path.GetFullPath(path);
            try
            {
                string json = File.ReadAllText(full, Encoding.UTF8);
                VfxEffectDocument doc = VfxEffectDocument.Deserialize(json);
                VfxCompileResult compile = VfxBinaryCompiler.Compile(doc, mobileParticleTickBudget);
                int errors = compile.Diagnostics.Count(static d => d.Severity == VfxDiagnosticSeverity.Error);
                int warnings = compile.Diagnostics.Count(static d => d.Severity == VfxDiagnosticSeverity.Warning);
                List<string> messages = compile.Diagnostics.Select(static d => $"[{d.Severity}] {d.Code}: {d.Message}").ToList();

                int meshEmitterCount = doc.Emitters.Count(static e => e.RenderMode == VfxRenderKind.Mesh);
                if (!compile.IsOk || compile.AvfxBytes is null)
                {
                    results.Add(new VfxBatchAssetResult(
                        full, doc.Id, Passed: false, 0, null,
                        doc.Emitters.Count, doc.Emitters.Sum(static e => e.SubEmitters.Count),
                        0, 0, 0, 0, errors, warnings, messages, 0UL, meshEmitterCount));
                    continue;
                }

                VfxSimulationSummary sim = VfxCpuSimulator.Simulate(doc, maxTick, keyframes);
                bool allFinite = true;
                foreach (VfxTickSnapshot snap in sim.KeyframeSnapshots.Values)
                {
                    foreach (VfxSimulatedParticle p in snap.Particles)
                    {
                        if (!float.IsFinite(p.Position.X) || !float.IsFinite(p.Position.Y) || !float.IsFinite(p.Position.Z) ||
                            !float.IsFinite(p.Width) || !float.IsFinite(p.Height) || !float.IsFinite(p.Alpha))
                        {
                            allFinite = false;
                            messages.Add($"[Error] NonFiniteSimulation: non-finite particle state at tick {snap.Tick}.");
                            errors++;
                            break;
                        }
                    }
                    if (!allFinite) break;
                }

                string sha = Convert.ToHexStringLower(SHA256.HashData(compile.AvfxBytes));
                bool passed = compile.IsOk && errors == 0 && allFinite;
                results.Add(new VfxBatchAssetResult(
                    full,
                    doc.Id,
                    passed,
                    compile.AvfxBytes.Length,
                    sha,
                    doc.Emitters.Count,
                    doc.Emitters.Sum(static e => e.SubEmitters.Count),
                    sim.PeakLiveParticles,
                    sim.TotalCumulativeParticleTicks,
                    sim.TotalSubEmitterSpawns,
                    sim.TotalSpawnRejected,
                    errors,
                    warnings,
                    messages,
                    sim.TotalCollisions,
                    meshEmitterCount));
            }
            catch (Exception ex)
            {
                results.Add(new VfxBatchAssetResult(
                    full, Path.GetFileNameWithoutExtension(full), Passed: false, 0, null,
                    0, 0, 0, 0, 0, 0, 1, 0, [$"Exception: {ex.Message}"]));
            }
        }

        int passedCount = results.Count(static r => r.Passed);
        int failedCount = results.Count - passedCount;
        return new VfxBatchVerificationReport(
            ReportSchema,
            Passed: results.Count > 0 && failedCount == 0,
            TotalAssets: results.Count,
            PassedAssets: passedCount,
            FailedAssets: failedCount,
            MaxTick: maxTick,
            Assets: results);
    }

    public static string SerializeReport(VfxBatchVerificationReport report) =>
        JsonSerializer.Serialize(report, ReportJsonOptions);
}

public sealed record VfxVulkanPreviewLaunchResult(
    bool Ok,
    string Message,
    string? AvfxPath,
    string? RuntimeExecutable,
    int? ExitCode = null);

// Compiles a VfxEffectDocument to .avfx v3 and launches `atlantis_runtime --vfx-preview` (Spec 0289 R4 / ADR 0326 D3).
public static class VfxRuntimePreviewLauncher
{
    public static string? FindRuntimeExecutable(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string full = Path.GetFullPath(explicitPath);
            return File.Exists(full) ? full : null;
        }

        string[] startDirs = [Environment.CurrentDirectory, AppContext.BaseDirectory];
        string[] relativeCandidates =
        [
            "atlantis_runtime.exe",
            Path.Combine("bin", "atlantis_runtime.exe"),
            Path.Combine("src", "runtime", "Debug", "atlantis_runtime.exe"),
            Path.Combine("src", "runtime", "Release", "atlantis_runtime.exe"),
            Path.Combine("build", "src", "runtime", "Debug", "atlantis_runtime.exe"),
            Path.Combine("build", "src", "runtime", "Release", "atlantis_runtime.exe"),
        ];

        foreach (string start in startDirs)
        {
            DirectoryInfo? dir = new DirectoryInfo(start);
            for (int depth = 0; dir is not null && depth < 8; ++depth, dir = dir.Parent)
            {
                foreach (string rel in relativeCandidates)
                {
                    string candidate = Path.Combine(dir.FullName, rel);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        return null;
    }

    public static (bool Ok, string? AvfxPath, string Message) WritePreviewAvfx(VfxEffectDocument doc, string outputDir)
    {
        VfxCompileResult compile = VfxBinaryCompiler.Compile(doc);
        if (!compile.IsOk || compile.AvfxBytes is null)
        {
            string detail = compile.Diagnostics.FirstOrDefault()?.Message ?? "Compilation failed.";
            return (false, null, $"Cannot preview '{doc.Id}': {detail}");
        }
        Directory.CreateDirectory(outputDir);
        string safeName = string.Concat(doc.Id.Select(static c =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '_' or '-' ? c : '_'));
        string avfxPath = Path.Combine(outputDir, $"{safeName}.avfx");
        File.WriteAllBytes(avfxPath, compile.AvfxBytes);
        return (true, avfxPath, $"Compiled '{doc.Id}' ({compile.AvfxBytes.Length} B) -> '{avfxPath}'.");
    }

    public static IReadOnlyList<string> BuildPreviewArguments(
        string avfxPath,
        string? captureDir = null,
        IReadOnlyList<int>? captureTicks = null,
        uint? seed = null,
        string? renderPath = null)
    {
        var args = new List<string> { "--vfx-preview", avfxPath };
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            args.Add("--vfx-capture-dir");
            args.Add(captureDir);
        }
        if (captureTicks is { Count: > 0 })
        {
            args.Add("--vfx-ticks");
            args.Add(string.Join(",", captureTicks));
        }
        if (seed.HasValue)
        {
            args.Add("--vfx-seed");
            args.Add(seed.Value.ToString());
        }
        if (!string.IsNullOrWhiteSpace(renderPath))
        {
            args.Add("--render-path");
            args.Add(renderPath);
        }
        return args;
    }

    public static VfxVulkanPreviewLaunchResult LaunchPreview(
        VfxEffectDocument doc,
        string? runtimeExecutable = null,
        string? tempDir = null,
        string? captureDir = null,
        IReadOnlyList<int>? captureTicks = null,
        uint? seed = null,
        string? renderPath = null)
    {
        string outDir = string.IsNullOrWhiteSpace(tempDir)
            ? Path.Combine(Path.GetTempPath(), "atlantis_vfx_preview")
            : Path.GetFullPath(tempDir);
        (bool compiled, string? avfxPath, string compileMsg) = WritePreviewAvfx(doc, outDir);
        if (!compiled || avfxPath is null)
        {
            return new VfxVulkanPreviewLaunchResult(false, compileMsg, null, null);
        }

        string? exe = FindRuntimeExecutable(runtimeExecutable);
        if (exe is null)
        {
            return new VfxVulkanPreviewLaunchResult(
                false,
                $"Compiled '{avfxPath}', but atlantis_runtime.exe was not found. Pass --runtime <path> or build atlantis_runtime first.",
                avfxPath,
                null);
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
            UseShellExecute = false,
        };
        foreach (string arg in BuildPreviewArguments(avfxPath, captureDir, captureTicks, seed, renderPath))
        {
            psi.ArgumentList.Add(arg);
        }

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            return new VfxVulkanPreviewLaunchResult(false, $"Failed to launch '{exe}'.", avfxPath, exe);
        }

        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            proc.WaitForExit();
            bool ok = proc.ExitCode == 0;
            return new VfxVulkanPreviewLaunchResult(
                ok,
                ok ? $"Vulkan preview captured to '{captureDir}'." : $"atlantis_runtime exited with code {proc.ExitCode}.",
                avfxPath,
                exe,
                proc.ExitCode);
        }

        return new VfxVulkanPreviewLaunchResult(true, $"Launched live Vulkan preview for '{doc.Id}'.", avfxPath, exe);
    }
}

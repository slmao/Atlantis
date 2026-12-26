using System;
using System.Buffers.Binary;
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
    int MeshEmitterCount = 0,
    double EstimatedPeakOverdraw = 0.0,
    int GpuComputeEmitterCount = 0,
    int CustomMeshEmitterCount = 0,
    bool DesktopBudgetPass = true,
    bool MobileBudgetPass = true);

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

    public static (double EstimatedPeakOverdraw, int GpuComputeEmitterCount, int CustomMeshEmitterCount, bool DesktopBudgetPass, bool MobileBudgetPass)
        EvaluateBudget(VfxEffectDocument doc, VfxSimulationSummary sim)
    {
        int gpuComputeCount = doc.Emitters.Count(static e => e.SimulationTier == VfxSimulationTierKind.GpuCompute);
        int customMeshCount = doc.Emitters.Count(static e =>
            VfxBinaryCompiler.TryParseCanonicalGuidBytes(e.CustomMeshAssetGuid, out byte[] b) && b.Any(static x => x != 0));

        // Conservative screen-space overdraw estimate on a 4 m x 4 m reference view plane (16 m^2).
        const double referenceViewAreaM2 = 16.0;
        double peakOverdraw = 0.0;
        foreach (VfxTickSnapshot snap in sim.KeyframeSnapshots.Values)
        {
            double frameArea = 0.0;
            foreach (VfxSimulatedParticle p in snap.Particles)
            {
                if (p.Alpha <= 0.01f) continue;
                double w = Math.Max(0.0, p.Width);
                double h = Math.Max(0.0, p.Height);
                frameArea += w * h;
            }
            double overdraw = frameArea / referenceViewAreaM2;
            if (overdraw > peakOverdraw) peakOverdraw = overdraw;
        }
        peakOverdraw = Math.Round(peakOverdraw, 3);

        bool desktopPass = sim.PeakLiveParticles <= 65536 && peakOverdraw <= 24.0;
        bool mobilePass = sim.PeakLiveParticles <= 256 && peakOverdraw <= 4.0 && gpuComputeCount == 0;
        return (peakOverdraw, gpuComputeCount, customMeshCount, desktopPass, mobilePass);
    }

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
                int gpuComputeEmitterCount = doc.Emitters.Count(static e => e.SimulationTier == VfxSimulationTierKind.GpuCompute);
                int customMeshEmitterCount = doc.Emitters.Count(static e =>
                    VfxBinaryCompiler.TryParseCanonicalGuidBytes(e.CustomMeshAssetGuid, out byte[] b) && b.Any(static x => x != 0));
                if (!compile.IsOk || compile.AvfxBytes is null)
                {
                    results.Add(new VfxBatchAssetResult(
                        full, doc.Id, Passed: false, 0, null,
                        doc.Emitters.Count, doc.Emitters.Sum(static e => e.SubEmitters.Count),
                        0, 0, 0, 0, errors, warnings, messages, 0UL, meshEmitterCount,
                        0.0, gpuComputeEmitterCount, customMeshEmitterCount, false, false));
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

                (double peakOverdraw, int gpuCount, int customCount, bool desktopPass, bool mobilePass) = EvaluateBudget(doc, sim);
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
                    meshEmitterCount,
                    peakOverdraw,
                    gpuCount,
                    customCount,
                    desktopPass,
                    mobilePass));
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

// Compiles a VfxEffectDocument to .avfx v5 + optional atomic .avfx.textures preview sidecar and launches
// `atlantis_runtime --vfx-preview` (Spec 0289 R4 / Spec 0318 R1 / ADR 0326 D3 / ADR 0352 D1).
public static class VfxRuntimePreviewLauncher
{
    public const uint PreviewTextureSidecarVersion = 1u;
    private static ReadOnlySpan<byte> PreviewTextureSidecarMagic =>
        new byte[] { (byte)'A', (byte)'T', (byte)'L', (byte)'V', (byte)'F', (byte)'X', (byte)'T', 0 };

    public static string GetPreviewTextureSidecarPath(string avfxPath) => avfxPath + ".textures";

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

    private sealed record PreviewTextureEntry(
        uint LogicalSlot,
        int Width,
        int Height,
        bool NearestFilter,
        byte[] RgbaPixels);

    private static (bool Ok, VfxEffectDocument? ReboundDoc, List<PreviewTextureEntry> Textures, string? Error)
        PreparePreviewTextures(VfxEffectDocument doc, string? projectRoot, string? catalogPath)
    {
        bool anyBound = doc.Emitters.Any(static e =>
            !string.IsNullOrWhiteSpace(e.TextureAssetPath) || !string.IsNullOrWhiteSpace(e.TextureAssetGuid));
        if (!anyBound)
        {
            return (true, doc, [], null);
        }

        string? resolvedRoot = !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot)
            ? Path.GetFullPath(projectRoot)
            : null;
        string? resolvedCatalog = !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath)
            ? Path.GetFullPath(catalogPath)
            : (resolvedRoot is not null && File.Exists(Path.Combine(resolvedRoot, "assets", "asset_catalog.txt"))
                ? Path.Combine(resolvedRoot, "assets", "asset_catalog.txt")
                : null);
        if (resolvedRoot is null && resolvedCatalog is not null)
        {
            DirectoryInfo? catDir = new FileInfo(resolvedCatalog).Directory;
            resolvedRoot = catDir is not null && catDir.Name.Equals("assets", StringComparison.OrdinalIgnoreCase) && catDir.Parent is not null
                ? catDir.Parent.FullName
                : catDir?.FullName;
        }

        Dictionary<string, VfxCatalogAssetEntry> catalogTextures = resolvedCatalog is not null
            ? VfxCatalogAssetBrowser.LoadTextures(resolvedCatalog)
                .ToDictionary(static e => e.Guid, static e => e, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, VfxCatalogAssetEntry>(StringComparer.OrdinalIgnoreCase);
        string? catalogDir = resolvedCatalog is not null ? Path.GetDirectoryName(resolvedCatalog) : null;

        var reservedManualSlots = new HashSet<uint>();
        foreach (VfxEmitterModel em in doc.Emitters)
        {
            if (string.IsNullOrWhiteSpace(em.TextureAssetPath) && string.IsNullOrWhiteSpace(em.TextureAssetGuid) &&
                em.TextureSlotIndex > 0u && em.TextureSlotIndex <= VfxTextureCodec.MaxPackageTextureSlots)
            {
                reservedManualSlots.Add(em.TextureSlotIndex);
            }
        }

        var decodedByKey = new Dictionary<string, (string Sha256, bool Nearest, int W, int H, byte[] Rgba)>(StringComparer.Ordinal);
        var keyByEmitterIdx = new Dictionary<int, string>();
        for (int i = 0; i < doc.Emitters.Count; ++i)
        {
            VfxEmitterModel em = doc.Emitters[i];
            bool hasPath = !string.IsNullOrWhiteSpace(em.TextureAssetPath);
            bool hasGuid = !string.IsNullOrWhiteSpace(em.TextureAssetGuid);
            if (!hasPath && !hasGuid) continue;
            if (hasPath && hasGuid)
            {
                return (false, null, [], $"Emitter '{em.Id}' sets both textureAssetPath and textureAssetGuid.");
            }

            string? resolvedFile = null;
            string label;
            if (hasPath)
            {
                string normPath = em.TextureAssetPath!.Trim().Replace('\\', '/');
                label = normPath;
                if (!VfxPackageBuilder.IsSafeRelativePath(normPath) || !VfxTextureCodec.IsSupportedTextureFileName(normPath))
                {
                    return (false, null, [], $"Emitter '{em.Id}' has invalid textureAssetPath '{em.TextureAssetPath}'.");
                }
                resolvedFile = ResolvePreviewTextureFile(resolvedRoot, normPath);
                if (resolvedFile is null)
                {
                    return (false, null, [], $"Emitter '{em.Id}' textureAssetPath '{normPath}' was not found under project root '{resolvedRoot ?? "(none)"}'.");
                }
            }
            else
            {
                string guidNorm = em.TextureAssetGuid!.Trim().ToLowerInvariant();
                label = guidNorm;
                if (!catalogTextures.TryGetValue(guidNorm, out VfxCatalogAssetEntry? catEntry))
                {
                    return (false, null, [], $"Emitter '{em.Id}' textureAssetGuid '{guidNorm}' was not found in catalog as type=texture.");
                }
                resolvedFile = ResolvePreviewCatalogTextureFile(catalogDir, resolvedRoot, catEntry.Path);
                if (resolvedFile is null)
                {
                    return (false, null, [], $"Emitter '{em.Id}' catalog texture '{catEntry.Path}' (GUID '{guidNorm}') was not found on disk.");
                }
            }

            byte[] fileBytes = File.ReadAllBytes(resolvedFile);
            if (!VfxTextureCodec.TryDecodeRgba8(fileBytes, resolvedFile, out VfxTextureInfo? info, out byte[] rgba, out string? errCode, out string? errMsg) ||
                info is null)
            {
                return (false, null, [], $"Emitter '{em.Id}' texture '{label}' failed decode ({errCode ?? "InvalidTextureAsset"}): {errMsg}");
            }
            string sha = Convert.ToHexStringLower(SHA256.HashData(fileBytes));
            string dedupKey = $"{sha}|{(em.TextureNearestFilter ? '1' : '0')}";
            if (!decodedByKey.ContainsKey(dedupKey))
            {
                decodedByKey[dedupKey] = (sha, em.TextureNearestFilter, info.Width, info.Height, rgba);
            }
            keyByEmitterIdx[i] = dedupKey;
        }

        var slotByKey = new Dictionary<string, uint>(StringComparer.Ordinal);
        var textures = new List<PreviewTextureEntry>(decodedByKey.Count);
        uint nextSlot = 1u;
        foreach (KeyValuePair<string, (string Sha256, bool Nearest, int W, int H, byte[] Rgba)> kv in decodedByKey
                     .OrderBy(static x => x.Value.Sha256, StringComparer.Ordinal)
                     .ThenBy(static x => x.Value.Nearest ? 1 : 0))
        {
            while (nextSlot <= VfxTextureCodec.MaxPackageTextureSlots && reservedManualSlots.Contains(nextSlot))
                nextSlot++;
            if (nextSlot > VfxTextureCodec.MaxPackageTextureSlots)
            {
                return (false, null, [], $"Preview requires more than {VfxTextureCodec.MaxPackageTextureSlots} unique texture slots.");
            }
            uint slot = nextSlot++;
            slotByKey[kv.Key] = slot;
            textures.Add(new PreviewTextureEntry(slot, kv.Value.W, kv.Value.H, kv.Value.Nearest, kv.Value.Rgba));
        }

        VfxEffectDocument rebound = doc.Clone();
        foreach (KeyValuePair<int, string> kv in keyByEmitterIdx)
        {
            rebound.Emitters[kv.Key].TextureSlotIndex = slotByKey[kv.Value];
        }
        return (true, rebound, textures, null);
    }

    private static string? ResolvePreviewTextureFile(string? projectRoot, string safeRelativePath)
    {
        string osRel = safeRelativePath.Replace('/', Path.DirectorySeparatorChar);
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var roots = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            roots.Add(projectRoot);
            roots.Add(Path.Combine(projectRoot, "assets"));
        }
        roots.Add(Environment.CurrentDirectory);
        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            string fullRoot = Path.GetFullPath(root);
            string prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(fullRoot, osRel));
            if (candidate.StartsWith(prefix, cmp) && File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static string? ResolvePreviewCatalogTextureFile(string? catalogDir, string? projectRoot, string catalogPath)
    {
        string osRel = catalogPath.Replace('/', Path.DirectorySeparatorChar);
        if (!string.IsNullOrWhiteSpace(catalogDir))
        {
            string inCat = Path.GetFullPath(Path.Combine(catalogDir, osRel));
            if (File.Exists(inCat)) return inCat;
        }
        return ResolvePreviewTextureFile(projectRoot, catalogPath.Replace('\\', '/'));
    }

    private static byte[] SerializePreviewTextureSidecar(IReadOnlyList<PreviewTextureEntry> textures)
    {
        long totalBytes = 16L;
        foreach (PreviewTextureEntry t in textures)
        {
            totalBytes += 16L + t.RgbaPixels.Length;
        }
        byte[] buf = new byte[checked((int)totalBytes)];
        PreviewTextureSidecarMagic.CopyTo(buf.AsSpan(0, 8));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), PreviewTextureSidecarVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), (uint)textures.Count);
        int pos = 16;
        foreach (PreviewTextureEntry t in textures)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos, 4), t.LogicalSlot);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 4, 4), (uint)t.Width);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 8, 4), (uint)t.Height);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 12, 4), t.NearestFilter ? 1u : 0u);
            pos += 16;
            Buffer.BlockCopy(t.RgbaPixels, 0, buf, pos, t.RgbaPixels.Length);
            pos += t.RgbaPixels.Length;
        }
        return buf;
    }

    public static (bool Ok, string? AvfxPath, string Message) WritePreviewAvfx(
        VfxEffectDocument doc,
        string outputDir,
        string? projectRoot = null,
        string? catalogPath = null)
    {
        (bool texOk, VfxEffectDocument? compileDoc, List<PreviewTextureEntry> textures, string? texErr) =
            PreparePreviewTextures(doc, projectRoot, catalogPath);
        if (!texOk || compileDoc is null)
        {
            return (false, null, $"Cannot preview '{doc.Id}': {texErr}");
        }

        VfxCompileResult compile = VfxBinaryCompiler.Compile(compileDoc);
        if (!compile.IsOk || compile.AvfxBytes is null)
        {
            string detail = compile.Diagnostics.FirstOrDefault()?.Message ?? "Compilation failed.";
            return (false, null, $"Cannot preview '{doc.Id}': {detail}");
        }

        Directory.CreateDirectory(outputDir);
        string safeName = string.Concat(doc.Id.Select(static c =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '_' or '-' ? c : '_'));
        string avfxPath = Path.Combine(outputDir, $"{safeName}.avfx");
        string sidecarPath = GetPreviewTextureSidecarPath(avfxPath);

        // Spec 0318 R1 / ADR 0352 D1: Commit (or clear) <avfxPath>.textures atomically BEFORE committing <avfxPath>
        // so atlantis_runtime's 250 ms hot-reload watcher never observes a new .avfx paired with a stale/partial sidecar.
        if (textures.Count > 0)
        {
            byte[] sidecarBytes = SerializePreviewTextureSidecar(textures);
            string tmpSidecar = sidecarPath + $".tmp.{Guid.NewGuid():N}";
            File.WriteAllBytes(tmpSidecar, sidecarBytes);
            File.Move(tmpSidecar, sidecarPath, overwrite: true);
        }
        else if (File.Exists(sidecarPath))
        {
            File.Delete(sidecarPath);
        }

        string tmpPath = avfxPath + $".tmp.{Guid.NewGuid():N}";
        File.WriteAllBytes(tmpPath, compile.AvfxBytes);
        File.Move(tmpPath, avfxPath, overwrite: true);

        string texNote = textures.Count > 0 ? $", {textures.Count} preview texture(s)" : "";
        return (true, avfxPath, $"Compiled '{doc.Id}' ({compile.AvfxBytes.Length} B{texNote}) -> '{avfxPath}'.");
    }

    public static (bool Ok, string? AvfxPath, string Message) WriteHotReloadAvfx(
        VfxEffectDocument doc,
        string outputDir,
        string? projectRoot = null,
        string? catalogPath = null)
    {
        (bool ok, string? avfxPath, string msg) = WritePreviewAvfx(doc, outputDir, projectRoot, catalogPath);
        return ok
            ? (true, avfxPath, $"Hot-reload .avfx exported atomically -> '{avfxPath}'. ({msg})")
            : (false, null, msg);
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
        string? renderPath = null,
        string? projectRoot = null,
        string? catalogPath = null)
    {
        string outDir = string.IsNullOrWhiteSpace(tempDir)
            ? Path.Combine(Path.GetTempPath(), "atlantis_vfx_preview")
            : Path.GetFullPath(tempDir);
        (bool compiled, string? avfxPath, string compileMsg) = WritePreviewAvfx(doc, outDir, projectRoot, catalogPath);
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

public sealed record VfxCatalogAssetEntry(
    string Guid,
    string Type,
    string Path,
    string DisplayName);

public sealed record VfxProjectTextureEntry(
    string DisplayName,
    string? RelativePath,
    string? CatalogGuid,
    string FullFilePath,
    string Format,
    int Width,
    int Height);

// Pure managed parser for assets/asset_catalog.txt (Spec 0292 R4-R5 / Spec 0316 R2 / ADR 0329 D4). Zero NuGet dependencies.
public static class VfxCatalogAssetBrowser
{
    private static readonly HashSet<string> ExcludedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "cooked", "build", "bin", "obj", ".git", "dist",
    };

    public static IReadOnlyList<VfxCatalogAssetEntry> LoadFromFile(string catalogPath)
    {
        if (string.IsNullOrWhiteSpace(catalogPath) || !File.Exists(catalogPath))
        {
            return Array.Empty<VfxCatalogAssetEntry>();
        }

        var entries = new List<VfxCatalogAssetEntry>();
        foreach (string rawLine in File.ReadLines(catalogPath, Encoding.UTF8))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith("asset:", StringComparison.OrdinalIgnoreCase)) continue;

            string? guid = null;
            string? type = null;
            string? path = null;
            string body = line["asset:".Length..].Trim();
            foreach (string token in body.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = token.IndexOf('=');
                if (eq <= 0 || eq + 1 >= token.Length) continue;
                string key = token[..eq];
                string val = token[(eq + 1)..];
                if (key.Equals("guid", StringComparison.OrdinalIgnoreCase)) guid = val;
                else if (key.Equals("type", StringComparison.OrdinalIgnoreCase)) type = val;
                else if (key.Equals("path", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("artifact", StringComparison.OrdinalIgnoreCase)) path = val;
            }

            if (string.IsNullOrWhiteSpace(guid) || string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(path))
                continue;
            if (!VfxBinaryCompiler.TryParseCanonicalGuidBytes(guid, out _))
                continue;

            string display = Path.GetFileNameWithoutExtension(path);
            if (display.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase))
            {
                display = display[..^".mesh".Length];
            }
            entries.Add(new VfxCatalogAssetEntry(guid.ToLowerInvariant(), type.ToLowerInvariant(), path, display));
        }

        return entries
            .OrderBy(static e => e.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<VfxCatalogAssetEntry> LoadMeshes(string catalogPath) =>
        LoadFromFile(catalogPath)
            .Where(static e => e.Type is "mesh" or "static_mesh")
            .ToArray();

    public static IReadOnlyList<VfxCatalogAssetEntry> LoadTextures(string catalogPath) =>
        LoadFromFile(catalogPath)
            .Where(static e => e.Type is "texture" or "texture2d")
            .ToArray();

    public static IReadOnlyList<VfxProjectTextureEntry> DiscoverProjectTextures(
        string? projectRoot,
        string? catalogPath = null)
    {
        var results = new List<VfxProjectTextureEntry>();
        var seenFullPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string? fullRoot = string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot)
            ? null
            : Path.GetFullPath(projectRoot);

        string? resolvedCatalog = !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath)
            ? Path.GetFullPath(catalogPath)
            : (fullRoot is not null && File.Exists(Path.Combine(fullRoot, "assets", "asset_catalog.txt"))
                ? Path.Combine(fullRoot, "assets", "asset_catalog.txt")
                : null);

        // 1. Scan project texture directories (assets/vfx/textures, assets/textures, and assets/vfx top-level).
        if (fullRoot is not null)
        {
            string[] candidateDirs =
            [
                Path.Combine(fullRoot, "assets", "vfx", "textures"),
                Path.Combine(fullRoot, "assets", "textures"),
                Path.Combine(fullRoot, "assets", "vfx"),
            ];
            var foundFiles = new List<string>();
            foreach (string dir in candidateDirs)
            {
                if (!Directory.Exists(dir)) continue;
                CollectTextureFiles(dir, foundFiles);
            }
            foundFiles.Sort(StringComparer.OrdinalIgnoreCase);

            foreach (string fullFile in foundFiles)
            {
                string canonical = Path.GetFullPath(fullFile);
                if (!seenFullPaths.Add(canonical)) continue;
                TryAddDiscoveredTexture(canonical, fullRoot, catalogGuid: null, results);
            }
        }

        // 2. Include catalog type=texture entries (preserving catalog GUID bindings).
        if (resolvedCatalog is not null)
        {
            string catalogDir = Path.GetDirectoryName(resolvedCatalog) ?? fullRoot ?? Environment.CurrentDirectory;
            foreach (VfxCatalogAssetEntry entry in LoadTextures(resolvedCatalog))
            {
                string? candidate = ResolveCatalogTextureFile(catalogDir, fullRoot, entry.Path);
                if (candidate is null || !File.Exists(candidate)) continue;
                string canonical = Path.GetFullPath(candidate);
                // If already discovered as a path entry, also attach a catalog-GUID entry when not identical, or keep catalog entry distinct.
                if (seenFullPaths.Add(canonical))
                {
                    TryAddDiscoveredTexture(canonical, fullRoot, catalogGuid: entry.Guid, results);
                }
                else
                {
                    // Replace path-only entry if it matches this catalog texture, or add a dedicated GUID entry?
                    // Keeping a dedicated GUID option lets artists bind either by path or by catalog GUID explicitly.
                    TryAddDiscoveredTexture(canonical, fullRoot, catalogGuid: entry.Guid, results, preferGuidOnly: true);
                }
            }
        }

        return results
            .OrderBy(static e => e.RelativePath ?? e.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static e => e.CatalogGuid ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void CollectTextureFiles(string dir, List<string> dst)
    {
        foreach (string file in Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            if (VfxTextureCodec.IsSupportedTextureFileName(file))
                dst.Add(file);
        }
        foreach (string sub in Directory.GetDirectories(dir))
        {
            string name = Path.GetFileName(sub);
            if (ExcludedDirs.Contains(name)) continue;
            CollectTextureFiles(sub, dst);
        }
    }

    private static string? ResolveCatalogTextureFile(string catalogDir, string? projectRoot, string catalogPath)
    {
        string norm = catalogPath.Replace('/', Path.DirectorySeparatorChar);
        string inCatalogDir = Path.Combine(catalogDir, norm);
        if (File.Exists(inCatalogDir)) return inCatalogDir;
        if (projectRoot is not null)
        {
            string inRoot = Path.Combine(projectRoot, norm);
            if (File.Exists(inRoot)) return inRoot;
            string inAssets = Path.Combine(projectRoot, "assets", norm);
            if (File.Exists(inAssets)) return inAssets;
        }
        return null;
    }

    private static void TryAddDiscoveredTexture(
        string fullFile,
        string? projectRoot,
        string? catalogGuid,
        List<VfxProjectTextureEntry> dst,
        bool preferGuidOnly = false)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(fullFile);
            if (!VfxTextureCodec.TryInspect(bytes, fullFile, out VfxTextureInfo? info, out _, out _) || info is null)
                return;

            string? relPath = null;
            if (!preferGuidOnly && projectRoot is not null && fullFile.StartsWith(projectRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                string rel = Path.GetRelativePath(projectRoot, fullFile).Replace('\\', '/');
                if (VfxPackageBuilder.IsSafeRelativePath(rel))
                    relPath = rel;
            }
            string display = Path.GetFileNameWithoutExtension(fullFile);
            dst.Add(new VfxProjectTextureEntry(
                display,
                preferGuidOnly ? null : relPath,
                preferGuidOnly ? catalogGuid : (relPath is null ? catalogGuid : null),
                fullFile,
                info.Format,
                info.Width,
                info.Height));
        }
        catch
        {
            // Ignore unreadable transient files during discovery.
        }
    }

    public static string? FindDefaultCatalogPath(string? startDirectory = null)
    {
        string start = string.IsNullOrWhiteSpace(startDirectory) ? Environment.CurrentDirectory : startDirectory;
        DirectoryInfo? dir = new DirectoryInfo(start);
        for (int depth = 0; dir is not null && depth < 8; ++depth, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "assets", "asset_catalog.txt");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}

public sealed record VfxReleaseAuditAssetResult(
    string FilePath,
    string DocumentId,
    bool Passed,
    bool CompilePass,
    bool DeterministicPass,
    bool FinitePass,
    bool CatalogGuidsResolved,
    bool DesktopBudgetPass,
    bool MobileBudgetPass,
    int AvfxBytes,
    string? AvfxSha256,
    int EmitterCount,
    int PeakLiveParticles,
    double EstimatedPeakOverdraw,
    int GpuComputeEmitterCount,
    int CustomMeshEmitterCount,
    IReadOnlyList<string> Messages);

public sealed record VfxReleaseAuditReport(
    string Schema,
    bool Passed,
    string TargetTier,
    int TotalAssets,
    int PassedAssets,
    int FailedAssets,
    int DesktopBudgetPassedAssets,
    int MobileBudgetPassedAssets,
    string? CatalogPath,
    int CatalogMeshCount,
    uint MaxTick,
    IReadOnlyList<VfxReleaseAuditAssetResult> Assets);

// Unified VFX V1 release acceptance auditor (Spec 0292 R5 / ADR 0329 D5).
public static class VfxReleaseAuditor
{
    public const string ReportSchema = "atlantis.vfx_release_audit/1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static VfxReleaseAuditReport RunReleaseAudit(
        string vfxDirectory,
        string? catalogPath = null,
        uint maxTick = 72u,
        string targetTier = "desktop")
    {
        if (string.IsNullOrWhiteSpace(vfxDirectory) || !Directory.Exists(vfxDirectory))
        {
            throw new DirectoryNotFoundException($"VFX directory not found: '{vfxDirectory}'.");
        }
        string normalizedTier = string.IsNullOrWhiteSpace(targetTier) ? "desktop" : targetTier.Trim().ToLowerInvariant();
        if (normalizedTier is not ("desktop" or "mobile"))
        {
            throw new ArgumentException($"Unsupported target tier '{targetTier}'. Expected 'desktop' or 'mobile'.", nameof(targetTier));
        }
        bool enforceMobile = normalizedTier == "mobile";

        string? resolvedCatalog = !string.IsNullOrWhiteSpace(catalogPath)
            ? Path.GetFullPath(catalogPath)
            : VfxCatalogAssetBrowser.FindDefaultCatalogPath(vfxDirectory);
        IReadOnlyList<VfxCatalogAssetEntry> catalogMeshes = resolvedCatalog is not null && File.Exists(resolvedCatalog)
            ? VfxCatalogAssetBrowser.LoadMeshes(resolvedCatalog)
            : Array.Empty<VfxCatalogAssetEntry>();
        var meshGuidSet = new HashSet<string>(catalogMeshes.Select(static m => m.Guid), StringComparer.OrdinalIgnoreCase);

        string[] files = Directory.GetFiles(vfxDirectory, "*.vfx.json", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        int[] keyframes = [0, 6, 10, 18, 26, 36, 44, 54, (int)Math.Min(maxTick, 72u)];
        var results = new List<VfxReleaseAuditAssetResult>(files.Length);

        foreach (string file in files)
        {
            string full = Path.GetFullPath(file);
            var messages = new List<string>();
            try
            {
                string json = File.ReadAllText(full, Encoding.UTF8);
                VfxEffectDocument doc = VfxEffectDocument.Deserialize(json);
                VfxCompileResult compile = VfxBinaryCompiler.Compile(doc);
                foreach (VfxDiagnostic d in compile.Diagnostics)
                {
                    messages.Add($"[{d.Severity}] {d.Code}: {d.Message}");
                }

                bool compilePass = compile.IsOk && compile.AvfxBytes is not null && compile.AvfxBytes.Length > 0;
                if (!compilePass)
                {
                    results.Add(new VfxReleaseAuditAssetResult(
                        full, doc.Id, Passed: false, CompilePass: false, DeterministicPass: false, FinitePass: false,
                        CatalogGuidsResolved: false, DesktopBudgetPass: false, MobileBudgetPass: false,
                        0, null, doc.Emitters.Count, 0, 0.0, 0, 0, messages));
                    continue;
                }

                // Determinism check: two independent simulations must produce bit-identical emitter trajectory hashes.
                VfxSimulationSummary sim1 = VfxCpuSimulator.Simulate(doc, maxTick, keyframes);
                VfxSimulationSummary sim2 = VfxCpuSimulator.Simulate(doc, maxTick, keyframes);
                bool deterministicPass = sim1.PeakLiveParticles == sim2.PeakLiveParticles &&
                                         sim1.TotalCumulativeParticleTicks == sim2.TotalCumulativeParticleTicks &&
                                         sim1.KeyframeSnapshots.Count == sim2.KeyframeSnapshots.Count;
                if (deterministicPass)
                {
                    foreach ((int tick, VfxTickSnapshot snap1) in sim1.KeyframeSnapshots)
                    {
                        if (!sim2.KeyframeSnapshots.TryGetValue(tick, out VfxTickSnapshot? snap2) ||
                            snap1.TotalLive != snap2.TotalLive ||
                            snap1.EmitterTrajectoryHashes.Count != snap2.EmitterTrajectoryHashes.Count)
                        {
                            deterministicPass = false;
                            break;
                        }
                        foreach ((string emId, ulong hash1) in snap1.EmitterTrajectoryHashes)
                        {
                            if (!snap2.EmitterTrajectoryHashes.TryGetValue(emId, out ulong hash2) || hash1 != hash2)
                            {
                                deterministicPass = false;
                                break;
                            }
                        }
                        if (!deterministicPass) break;
                    }
                }
                if (!deterministicPass)
                {
                    messages.Add("[Error] NonDeterministicSimulation: two identical simulation passes diverged.");
                }

                bool finitePass = true;
                foreach (VfxTickSnapshot snap in sim1.KeyframeSnapshots.Values)
                {
                    foreach (VfxSimulatedParticle p in snap.Particles)
                    {
                        if (!float.IsFinite(p.Position.X) || !float.IsFinite(p.Position.Y) || !float.IsFinite(p.Position.Z) ||
                            !float.IsFinite(p.Width) || !float.IsFinite(p.Height) || !float.IsFinite(p.Alpha))
                        {
                            finitePass = false;
                            messages.Add($"[Error] NonFiniteParticle: non-finite state at tick {snap.Tick}.");
                            break;
                        }
                    }
                    if (!finitePass) break;
                }

                // Catalog StaticMesh GUID resolution check.
                bool catalogGuidsOk = true;
                foreach (VfxEmitterModel em in doc.Emitters)
                {
                    if (string.IsNullOrWhiteSpace(em.CustomMeshAssetGuid)) continue;
                    if (!VfxBinaryCompiler.TryParseCanonicalGuidBytes(em.CustomMeshAssetGuid, out byte[] guidBytes) ||
                        !guidBytes.Any(static b => b != 0))
                    {
                        continue;
                    }
                    if (meshGuidSet.Count == 0 || !meshGuidSet.Contains(em.CustomMeshAssetGuid.Trim()))
                    {
                        catalogGuidsOk = false;
                        messages.Add($"[Error] UnresolvedCustomMeshGuid: emitter '{em.Id}' references mesh GUID '{em.CustomMeshAssetGuid}' not present in catalog.");
                    }
                }

                (double overdraw, int gpuCount, int customMeshCount, bool desktopPass, bool mobilePass) =
                    VfxBatchVerifier.EvaluateBudget(doc, sim1);
                if (!desktopPass)
                {
                    messages.Add($"[Error] DesktopBudgetExceeded: peak={sim1.PeakLiveParticles}, overdraw={overdraw:0.00}x.");
                }
                if (enforceMobile && !mobilePass)
                {
                    messages.Add($"[Error] MobileBudgetExceeded: peak={sim1.PeakLiveParticles}, overdraw={overdraw:0.00}x, gpuEmitters={gpuCount}, customMeshEmitters={customMeshCount}.");
                }

                string sha = Convert.ToHexStringLower(SHA256.HashData(compile.AvfxBytes!));
                bool budgetPass = enforceMobile ? (desktopPass && mobilePass) : desktopPass;
                bool passed = compilePass && deterministicPass && finitePass && catalogGuidsOk && budgetPass;
                results.Add(new VfxReleaseAuditAssetResult(
                    full, doc.Id, passed, compilePass, deterministicPass, finitePass, catalogGuidsOk,
                    desktopPass, mobilePass, compile.AvfxBytes!.Length, sha, doc.Emitters.Count,
                    sim1.PeakLiveParticles, overdraw, gpuCount, customMeshCount, messages));
            }
            catch (Exception ex)
            {
                messages.Add($"[Error] Exception: {ex.Message}");
                results.Add(new VfxReleaseAuditAssetResult(
                    full, Path.GetFileNameWithoutExtension(full), Passed: false, CompilePass: false,
                    DeterministicPass: false, FinitePass: false, CatalogGuidsResolved: false,
                    DesktopBudgetPass: false, MobileBudgetPass: false, 0, null, 0, 0, 0.0, 0, 0, messages));
            }
        }

        int passedAssets = results.Count(static r => r.Passed);
        int failedAssets = results.Count - passedAssets;
        return new VfxReleaseAuditReport(
            ReportSchema,
            Passed: results.Count > 0 && failedAssets == 0,
            TargetTier: normalizedTier,
            TotalAssets: results.Count,
            PassedAssets: passedAssets,
            FailedAssets: failedAssets,
            DesktopBudgetPassedAssets: results.Count(static r => r.DesktopBudgetPass),
            MobileBudgetPassedAssets: results.Count(static r => r.MobileBudgetPass),
            CatalogPath: resolvedCatalog,
            CatalogMeshCount: catalogMeshes.Count,
            MaxTick: maxTick,
            Assets: results);
    }

    public static string SerializeReport(VfxReleaseAuditReport report) =>
        JsonSerializer.Serialize(report, JsonOptions);
}

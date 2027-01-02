using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Rules.Core;

namespace Atlantis.PrototypeBridge;

// Generates Path B v3 (mode="gridAction") Simulation, IGameModule (4-way yaw, dynamic terrain, VFX/Audio, HUD, Trace assertions),
// Launcher (--trace-json / --fail-on-assertion), and deterministic preset .avfx/.wav feedback assets (Spec 0394 R6-R7 / ADR 0417 D5).
internal static class BehaviorIrV3Scaffolder
{
    private const uint AvfxSchemaVersionV1 = 1u;
    private const int AvfxCurveSamples = 16;

    internal sealed record StagedFeedbackResult(
        IReadOnlyList<string> StagedRelativePaths,
        IReadOnlyDictionary<string, (string? VfxRel, string? AudioRel)> EventAssetMap);

    // Built-in default preset mapping used when a v3 gridAction document leaves eventFeedback sparse or uses "preset:*" tokens.
    private static readonly IReadOnlyDictionary<string, (string? VfxPreset, string? AudioPreset)> DefaultEventPresets =
        new Dictionary<string, (string?, string?)>(StringComparer.Ordinal)
        {
            ["PlayerFired"] = ("preset:muzzle", "preset:shot"),
            ["EnemyFired"] = ("preset:muzzle_enemy", "preset:enemy_shot"),
            ["ShotBlockedHardWall"] = ("preset:spark", "preset:ricochet"),
            ["ShotBlockedInvuln"] = ("preset:spark_cyan", "preset:ricochet"),
            ["WallDamaged"] = ("preset:spark", "preset:wall_hit"),
            ["WallDestroyed"] = ("preset:debris", "preset:wall_break"),
            ["EnemyDestroyed"] = ("preset:explosion", "preset:explode"),
            ["PlayerDestroyed"] = ("preset:explosion", "preset:player_hit"),
            ["PlayerRespawned"] = ("preset:respawn", "preset:respawn"),
            ["CoreDamaged"] = ("preset:core_hit", "preset:core_hit"),
            ["EntryWarning"] = ("preset:warning", "preset:warning"),
            ["OutcomeChanged"] = (null, "preset:outcome"),
        };

    internal static string MapKeyHintToKeyCode(string? keyHint)
    {
        if (string.IsNullOrWhiteSpace(keyHint)) return "KeyCode.Space";
        string k = keyHint.Trim();
        if (k.Length == 1 && k[0] >= '0' && k[0] <= '9') return $"KeyCode.Num{k[0]}";
        if (k.Length == 1 && ((k[0] >= 'A' && k[0] <= 'Z') || (k[0] >= 'a' && k[0] <= 'z'))) return $"KeyCode.{char.ToUpperInvariant(k[0])}";
        return k.ToLowerInvariant() switch
        {
            "space" => "KeyCode.Space",
            "enter" or "return" => "KeyCode.Enter",
            "escape" or "esc" => "KeyCode.Escape",
            "tab" => "KeyCode.Tab",
            "uparrow" or "up" or "arrowup" => "KeyCode.UpArrow",
            "downarrow" or "down" or "arrowdown" => "KeyCode.DownArrow",
            "leftarrow" or "left" or "arrowleft" => "KeyCode.LeftArrow",
            "rightarrow" or "right" or "arrowright" => "KeyCode.RightArrow",
            "f1" => "KeyCode.F1",
            "f2" => "KeyCode.F2",
            "f3" => "KeyCode.F3",
            "f4" => "KeyCode.F4",
            "f5" => "KeyCode.F5",
            "f6" => "KeyCode.F6",
            "f7" => "KeyCode.F7",
            "f8" => "KeyCode.F8",
            "f9" => "KeyCode.F9",
            "f10" => "KeyCode.F10",
            "f11" => "KeyCode.F11",
            "f12" => "KeyCode.F12",
            _ => "KeyCode.Space",
        };
    }

    internal static (float MinX, float MinY, float MaxX, float MaxY)? MapTouchZoneToRect(string? touchZone)
    {
        if (string.IsNullOrWhiteSpace(touchZone)) return null;
        return touchZone.Trim().ToLowerInvariant() switch
        {
            "top_half" or "north_half" or "top" => (0.0f, 0.0f, 1.0f, 0.5f),
            "bottom_half" or "south_half" or "bottom" => (0.0f, 0.5f, 1.0f, 1.0f),
            "left_half" or "left" => (0.0f, 0.0f, 0.5f, 1.0f),
            "right_half" or "right" => (0.5f, 0.0f, 1.0f, 1.0f),
            "right_fire" or "fire_button" => (0.76f, 0.62f, 0.98f, 0.96f),
            "top_right_pause" => (0.84f, 0.0f, 0.92f, 0.12f),
            "top_right_restart" => (0.92f, 0.0f, 1.0f, 0.12f),
            "top_left_exit" => (0.0f, 0.0f, 0.10f, 0.12f),
            "full" => (0.0f, 0.0f, 1.0f, 1.0f),
            _ => null,
        };
    }

    // Stages deterministic .avfx v1 & PCM .wav feedback assets into stagingDir and returns relative paths for runtimeData/Content.
    internal static StagedFeedbackResult StageFeedbackAssets(string protoDir, string stagingDir, BehaviorIrDocument ir)
    {
        GridActionConfig cfg = ir.GridAction ?? throw new InvalidDataException("Behavior IR is not gridAction v3.");
        var stagedSet = new SortedSet<string>(StringComparer.Ordinal);
        var resolved = new SortedDictionary<string, (string? VfxRel, string? AudioRel)>(StringComparer.Ordinal);

        // If the IR explicitly defines eventFeedback, honor it directly; otherwise stage compact built-in defaults.
        IReadOnlyDictionary<string, GridEventFeedbackDef> sourceMap;
        if (cfg.EventFeedback is { Count: > 0 })
        {
            sourceMap = cfg.EventFeedback;
        }
        else
        {
            var defaults = new Dictionary<string, GridEventFeedbackDef>(StringComparer.Ordinal);
            foreach (var kv in DefaultEventPresets)
                defaults[kv.Key] = new GridEventFeedbackDef(kv.Value.VfxPreset, kv.Value.AudioPreset);
            sourceMap = defaults;
        }

        foreach (string eventKind in sourceMap.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            GridEventFeedbackDef def = sourceMap[eventKind];
            string? vfxRel = StageSingleAsset(protoDir, stagingDir, def.VfxAsset, isVfx: true, stagedSet);
            string? audioRel = StageSingleAsset(protoDir, stagingDir, def.AudioAsset, isVfx: false, stagedSet);
            if (vfxRel is not null || audioRel is not null)
                resolved[eventKind] = (vfxRel, audioRel);
        }

        return new StagedFeedbackResult(stagedSet.ToList(), resolved);
    }

    private static string? StageSingleAsset(string protoDir, string stagingDir, string? spec, bool isVfx, SortedSet<string> stagedSet)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        string trimmed = spec.Trim();
        if (trimmed.StartsWith("preset:", StringComparison.Ordinal))
        {
            string rawName = trimmed["preset:".Length..].Trim().ToLowerInvariant();
            string cleanName = SanitizePresetName(rawName);
            string rel = isVfx ? $"gameplay/presentation/vfx/{cleanName}.avfx" : $"gameplay/presentation/audio/{cleanName}.wav";
            if (stagedSet.Add(rel))
            {
                string dst = Path.Combine(stagingDir, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                byte[] bytes = isVfx ? BuildPresetAvfxV1(cleanName) : BuildPresetWavPcm16(cleanName);
                File.WriteAllBytes(dst, bytes);
            }
            return rel;
        }

        string norm = PrototypeContractCodec.ValidateRelativePath(trimmed, isVfx ? "eventFeedback.vfxAsset" : "eventFeedback.audioAsset");
        string srcFull = PrototypeContractCodec.ResolveSafeChildPath(protoDir, norm, isVfx ? "eventFeedback.vfxAsset" : "eventFeedback.audioAsset");
        if (!File.Exists(srcFull))
            throw new ContractException("PB_FEEDBACK_ASSET_NOT_FOUND", $"Feedback asset not found: '{norm}'.", isVfx ? "eventFeedback.vfxAsset" : "eventFeedback.audioAsset");
        if (stagedSet.Add(norm))
        {
            string dst = Path.Combine(stagingDir, norm.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(srcFull, dst, overwrite: true);
        }
        return norm;
    }

    private static string SanitizePresetName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "default";
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; ++i)
        {
            char c = raw[i];
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "default";
    }

    // Emits a byte-exact .avfx v1 binary matching C++ asset_system::decodeVfxArtifact and HeadlessVfxView (Spec 0287 / ADR 0417 D5).
    internal static byte[] BuildPresetAvfxV1(string presetName)
    {
        var (r, g, b, burst, speedMin, speedMax, lifeMin, lifeMax, sizeMin, sizeMax, hdr, blendMode, procShape) = presetName switch
        {
            "muzzle" => (1.0f, 0.85f, 0.35f, 8u, 1.5f, 3.8f, 6u, 12u, 0.14f, 0.24f, 2.4f, (byte)1, (byte)1),
            "muzzle_enemy" => (1.0f, 0.35f, 0.18f, 8u, 1.4f, 3.4f, 6u, 12u, 0.14f, 0.24f, 2.4f, (byte)1, (byte)1),
            "spark" => (1.0f, 0.72f, 0.22f, 12u, 2.0f, 5.2f, 8u, 16u, 0.08f, 0.16f, 2.8f, (byte)1, (byte)2),
            "spark_cyan" => (0.25f, 0.90f, 1.0f, 12u, 1.8f, 4.4f, 8u, 16u, 0.10f, 0.18f, 2.6f, (byte)1, (byte)2),
            "debris" => (0.78f, 0.52f, 0.30f, 20u, 1.6f, 4.8f, 14u, 28u, 0.16f, 0.30f, 1.4f, (byte)0, (byte)3),
            "explosion" => (1.0f, 0.45f, 0.12f, 28u, 2.2f, 6.2f, 14u, 30u, 0.20f, 0.42f, 3.2f, (byte)1, (byte)1),
            "respawn" => (0.22f, 0.88f, 1.0f, 18u, 1.0f, 3.0f, 12u, 24u, 0.16f, 0.30f, 2.5f, (byte)1, (byte)1),
            "core_hit" => (1.0f, 0.22f, 0.20f, 24u, 1.8f, 5.5f, 14u, 28u, 0.18f, 0.38f, 3.4f, (byte)1, (byte)1),
            "warning" => (1.0f, 0.58f, 0.10f, 10u, 0.6f, 1.8f, 12u, 20u, 0.18f, 0.28f, 2.2f, (byte)1, (byte)1),
            _ => (0.95f, 0.80f, 0.40f, 12u, 1.2f, 3.5f, 10u, 18u, 0.12f, 0.24f, 2.0f, (byte)1, (byte)1),
        };

        string progId = $"preset_{presetName}";
        string emitterId = "burst";
        uint stableHash = ComputeFnv1a32(emitterId);
        uint seed = ComputeFnv1a32(progId);
        if (seed == 0u) seed = 1u;

        using var ms = new MemoryStream(640);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // Header (32 B)
        w.Write((byte)'A');
        w.Write((byte)'V');
        w.Write((byte)'F');
        w.Write((byte)'X');
        w.Write(AvfxSchemaVersionV1);
        w.Write(60u);   // tickHz
        w.Write(seed);  // defaultSeed
        w.Write(0u);    // paramCount
        w.Write(1u);    // emitterCount
        w.Write(0u);    // flags
        w.Write(0u);    // reserved

        WriteUtf8String(w, progId);
        w.Write(-2.5f); w.Write(-0.5f); w.Write(-2.5f); // boundsMin
        w.Write(2.5f); w.Write(3.5f); w.Write(2.5f);    // boundsMax

        // Single deterministic burst emitter (matches VfxEmitterProgram v1 layout).
        WriteUtf8String(w, emitterId);
        w.Write(stableHash);
        w.Write((byte)1);         // enabled
        w.Write((byte)0);         // space = World
        w.Write((byte)1);         // emitShape = Sphere
        w.Write((byte)0);         // renderMode = Billboard
        w.Write(blendMode);       // PremultipliedAlpha=0, Additive=1
        w.Write(procShape);       // SoftRadialGlow=1, SparkStreak=2, SoftSmokePuff=3
        w.Write((byte)1);         // flipbookCols
        w.Write((byte)1);         // flipbookRows

        w.Write(0u);              // startTick
        w.Write(burst);           // burstCount
        w.Write(0.0f);            // ratePerSecond
        w.Write(1u);              // emitDurationTicks
        w.Write(1u);              // loopCount (one-shot)
        w.Write(60u);             // loopPeriodTicks
        w.Write(Math.Max(32u, burst * 2u)); // capacity

        w.Write(0.0f); w.Write(0.25f); w.Write(0.0f); // localOffset
        w.Write(0.18f);           // shapeRadius
        w.Write(0.85f);           // coneAngleRadians
        w.Write(speedMin);
        w.Write(speedMax);
        w.Write(0.0f);            // tiltMinRadians
        w.Write(0.0f);            // tiltMaxRadians
        w.Write(lifeMin);
        w.Write(lifeMax);
        w.Write(sizeMin);
        w.Write(sizeMax);
        w.Write(0.0f);            // rotationMinRadians
        w.Write(0.0f);            // rotationMaxRadians
        w.Write(r); w.Write(g); w.Write(b); w.Write(1.0f); // baseColorRgba

        w.Write(hdr);             // hdrIntensity
        w.Write(0.0f); w.Write(-4.5f); w.Write(0.0f); // gravity
        w.Write(1.2f);            // drag
        w.Write(0.0f);            // angularVelocityMin
        w.Write(0.0f);            // angularVelocityMax
        w.Write(0.06f);           // stretchFactor
        w.Write(0.04f);           // stretchMinLength
        w.Write(0.0f);            // flipbookFps
        w.Write(0.0f);            // buoyancy

        for (int i = 0; i < AvfxCurveSamples; ++i)
        {
            float t = i / (float)(AvfxCurveSamples - 1);
            w.Write(1.0f - 0.65f * t);
        }
        for (int i = 0; i < AvfxCurveSamples; ++i)
        {
            float t = i / (float)(AvfxCurveSamples - 1);
            float alpha = Math.Clamp(1.0f - t, 0.0f, 1.0f);
            w.Write(1.0f); w.Write(1.0f); w.Write(1.0f); w.Write(alpha);
        }

        w.Write(0u);              // textureSlotIndex
        w.Write(1.0f);            // intensityParamWeight
        w.Write(1.0f);            // tintParamWeight
        w.Write(0u);              // res0
        w.Write(0u);              // res1
        w.Flush();
        return ms.ToArray();
    }

    // Emits a deterministic 16-bit mono 22050 Hz PCM .wav clip for audio presets (Spec 0394 R6 / ADR 0417 D5).
    internal static byte[] BuildPresetWavPcm16(string presetName)
    {
        const int sampleRate = 22050;
        var (startHz, endHz, durationMs, noiseMix, gain) = presetName switch
        {
            "shot" => (620.0, 220.0, 75, 0.25, 0.42),
            "enemy_shot" => (420.0, 160.0, 85, 0.20, 0.38),
            "ricochet" => (1350.0, 760.0, 55, 0.10, 0.32),
            "wall_hit" => (260.0, 120.0, 70, 0.40, 0.40),
            "wall_break" => (220.0, 65.0, 140, 0.65, 0.50),
            "explode" => (180.0, 48.0, 180, 0.72, 0.55),
            "player_hit" => (240.0, 72.0, 190, 0.55, 0.55),
            "respawn" => (330.0, 880.0, 130, 0.05, 0.38),
            "warning" => (880.0, 660.0, 110, 0.0, 0.35),
            "core_hit" => (190.0, 82.0, 170, 0.45, 0.55),
            "outcome" => (523.25, 783.99, 160, 0.0, 0.40),
            _ => (480.0, 240.0, 80, 0.15, 0.36),
        };

        int sampleCount = (sampleRate * durationMs) / 1000;
        int dataBytes = sampleCount * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataBytes);
        w.Write(Encoding.ASCII.GetBytes("WAVE"));
        w.Write(Encoding.ASCII.GetBytes("fmt "));
        w.Write(16);              // PCM chunk size
        w.Write((short)1);        // PCM format
        w.Write((short)1);        // Mono
        w.Write(sampleRate);
        w.Write(sampleRate * 2);  // byteRate
        w.Write((short)2);        // blockAlign
        w.Write((short)16);       // bitsPerSample
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataBytes);

        uint lcg = ComputeFnv1a32(presetName) | 1u;
        double phase = 0.0;
        for (int i = 0; i < sampleCount; ++i)
        {
            double u = i / (double)Math.Max(1, sampleCount - 1);
            double freq = startHz + (endHz - startHz) * u;
            phase += (2.0 * Math.PI * freq) / sampleRate;
            double env = Math.Min(1.0, i / 40.0) * Math.Pow(1.0 - u, 1.8);
            lcg = unchecked(lcg * 1664525u + 1013904223u);
            double noise = ((lcg >> 16) / 32767.5) - 1.0;
            double sig = ((1.0 - noiseMix) * Math.Sin(phase) + noiseMix * noise) * env * gain;
            short pcm = (short)Math.Clamp((int)Math.Round(sig * 32767.0), short.MinValue, short.MaxValue);
            w.Write(pcm);
        }
        w.Flush();
        return ms.ToArray();
    }

    private static uint ComputeFnv1a32(string text)
    {
        uint h = 2166136261u;
        for (int i = 0; i < text.Length; ++i)
        {
            h ^= text[i];
            h = unchecked(h * 16777619u);
        }
        return h;
    }

    private static void WriteUtf8String(BinaryWriter w, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        w.Write((uint)bytes.Length);
        w.Write(bytes);
    }

    internal static string BuildSimulationCs(PrototypeManifest m, string entrySceneRel) => $$"""
#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Atlantis.Rules.Core;

namespace {{m.Name}}.GameLogic;

// Zero-translation v3 gridAction simulation delegating directly through {{m.Name}}Module so host and parity share one executor (Spec 0394).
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

    public static BehaviorIrEngine CreateEngine(
        string projectDir,
        string policy,
        bool interactiveMode = false,
        string? scheduleOverridePath = null,
        bool recordTickDigests = true,
        bool? useOptimizedKernel = null)
    {
        string schedPath = string.IsNullOrWhiteSpace(scheduleOverridePath)
            ? Path.Combine(projectDir, "gameplay", "schedules", "baseline.schedule.json")
            : Path.GetFullPath(scheduleOverridePath);
        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(schedPath);
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(projectDir, BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var (worldPos, worldMats) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(
            Path.Combine(projectDir, EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        bool effectiveO1 = useOptimizedKernel ?? BehaviorIrEngine.ReadO1OptimizedKernelFromProject(projectDir, defaultValue: false);
        return new BehaviorIrEngine(ir, sched, worldPos, policy, interactiveMode, worldMats, useOptimizedKernel: effectiveO1, recordTickDigests: recordTickDigests);
    }
}
""";

    internal static string BuildModuleCs(
        PrototypeManifest m,
        BehaviorIrDocument ir,
        IReadOnlyDictionary<string, (string? VfxRel, string? AudioRel)> feedbackAssetMap)
    {
        GridActionConfig cfg = ir.GridAction ?? throw new InvalidDataException("Behavior IR is not gridAction v3.");
        string defaultPolicy = ir.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal).FirstOrDefault() ?? "Interactive";

        var bindLines = new StringBuilder();
        var boundIds = new HashSet<string>(StringComparer.Ordinal);
        if (ir.InputBindings is { Count: > 0 })
        {
            foreach (BehaviorInputBinding ib in ir.InputBindings)
            {
                boundIds.Add(ib.ActionId);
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
        // Ensure standard gridAction controls are bound even when a minimal IR omits explicit key hints.
        void EnsureDefaultBinding(string id, string keysExpr, string? touchExpr = null)
        {
            if (boundIds.Add(id))
            {
                bindLines.Append("        map.BindAction(\"").Append(id).Append("\", ").Append(keysExpr).Append(");\n");
                if (touchExpr is not null) bindLines.Append("        ").Append(touchExpr).Append("\n");
            }
        }
        EnsureDefaultBinding("moveN", "KeyCode.W, KeyCode.UpArrow");
        EnsureDefaultBinding("moveE", "KeyCode.D, KeyCode.RightArrow");
        EnsureDefaultBinding("moveS", "KeyCode.S, KeyCode.DownArrow");
        EnsureDefaultBinding("moveW", "KeyCode.A, KeyCode.LeftArrow");
        EnsureDefaultBinding("fire", "KeyCode.Space", "map.BindTouchAction(\"fire\", 0.76f, 0.62f, 0.98f, 0.96f);");
        EnsureDefaultBinding("pause", "KeyCode.P", "map.BindTouchAction(\"pause\", 0.84f, 0.0f, 0.92f, 0.12f);");
        EnsureDefaultBinding("restart", "KeyCode.R", "map.BindTouchAction(\"restart\", 0.92f, 0.0f, 1.0f, 0.12f);");
        EnsureDefaultBinding("exit", "KeyCode.Escape");
        if (cfg.TouchStick is not null)
        {
            bindLines.Append(FormattableString.Invariant(
                $"        map.BindTouchStick2D(\"move_stick\", {(float)cfg.TouchStick.CenterX:0.###}f, {(float)cfg.TouchStick.CenterY:0.###}f, {(float)cfg.TouchStick.Radius:0.###}f, {(float)cfg.TouchStick.DeadZone:0.###}f);\n"));
        }

        // Resolve canonical action IDs per semantic kind (0..7) so custom actionId names map cleanly.
        string[] kindActionIds = { "moveN", "moveE", "moveS", "moveW", "fire", "pause", "restart", "exit" };
        if (ir.InputBindings is { Count: > 0 })
        {
            foreach (BehaviorInputBinding ib in ir.InputBindings)
            {
                int k = (ib.Kind ?? ib.ActionId) switch
                {
                    "moveN" => 0, "moveE" => 1, "moveS" => 2, "moveW" => 3,
                    "fire" => 4, "pause" => 5, "restart" => 6, "exit" => 7, _ => -1,
                };
                if (k >= 0) kindActionIds[k] = ib.ActionId;
            }
        }
        string actionIdsLiteral = string.Join(", ", kindActionIds.Select(static s => $"\"{s}\""));

        var feedbackInit = new StringBuilder();
        foreach (var kv in feedbackAssetMap)
        {
            string vfxLit = kv.Value.VfxRel is null ? "null" : $"\"{kv.Value.VfxRel}\"";
            string audLit = kv.Value.AudioRel is null ? "null" : $"\"{kv.Value.AudioRel}\"";
            feedbackInit.Append($"        [\"{kv.Key}\"] = ({vfxLit}, {audLit}),\n");
        }

        return $$"""
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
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

// Generic v3 gridAction IGameModule: concurrent held multi-key/touch input, pooled 4-way yaw/recoil/blink rendering,
// dynamic terrain SetActive & SetEntityEmissive, bounded catch-up PresentationEvent -> Vfx/Audio drain,
// declarative HUD, and Trace.AssertRule integration (Spec 0394 R2/R5/R6/R7 / ADR 0417).
public sealed class {{m.Name}}Module : IGameModule
{
    private const int MaxQueuedPresentationEvents = 512;
    private static readonly string[] SemanticActionIds = { {{actionIdsLiteral}} };
    private static readonly Dictionary<string, (string? VfxRel, string? AudioRel)> EventFeedbackAssets = new(StringComparer.Ordinal)
    {
{{feedbackInit}}    };

    private readonly string? _configuredProjectRoot;
    private readonly string _policy;
    private readonly string? _traceOutPath;
    private readonly ulong _seed;
    private readonly string _executionSource;
    private readonly bool _exitOnComplete;
    private readonly bool _interactiveMode;
    private readonly string? _scheduleOverridePath;
    private readonly string? _inputStreamPath;
    private readonly Dictionary<ulong, string> _captureRequests;

    private readonly Queue<BehaviorInputEvent> _manualInputQueue = new();
    private readonly BehaviorInputEvent[] _liveEventScratch = new BehaviorInputEvent[16];
    private readonly bool[] _prevHeld = new bool[5]; // moveN, moveE, moveS, moveW, fire
    private readonly List<BehaviorIrCheckpoint> _checkpoints = new(16);
    private readonly Queue<GridPresentationEvent> _queuedPresentationEvents = new(64);
    private readonly Dictionary<string, (AssetGuid Mesh, AssetGuid Material)> _actorTemplates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Stack<EntityGuid>> _freePool = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (EntityGuid Guid, string Key)> _liveEnemies = new();
    private readonly Dictionary<int, (EntityGuid Guid, string Key)> _liveProjectiles = new();
    private readonly Dictionary<int, bool> _enemyEmissiveActive = new();
    private readonly Dictionary<string, VfxProgramHandle> _vfxPrograms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AudioClipId> _audioClips = new(StringComparer.Ordinal);

    private EntityGuid[] _batchGuids = new EntityGuid[64];
    private TransformData[] _batchTransforms = new TransformData[64];
    private (AssetGuid Mesh, AssetGuid Material)? _defaultTemplate;
    private EntityGuid _playerEntity;
    private string _playerEntityKey = string.Empty;
    private bool _playerSpawned;
    private bool _playerLastActive = true;
    private bool _playerEmissiveOn;

    private EntityGuid[] _wallGuids = Array.Empty<EntityGuid>();
    private bool[] _wallActive = Array.Empty<bool>();
    private int[] _wallFlashTicks = Array.Empty<int>();
    private EntityGuid[] _entryWarningGuids = Array.Empty<EntityGuid>();
    private bool[] _entryWarningLit = Array.Empty<bool>();
    private EntityGuid _coreEntity;
    private EntityGuid _coreBeaconEntity;
    private TransformData _coreBeaconBaseTransform;
    private bool _hasCoreBeaconBase;
    private int _coreFlashTicks;
    private bool _coreEmissiveOn;

    private string? _resolvedProjectRoot;
    private string? _resolvedInputStreamSha256;
    private BehaviorIrEngine? _engine;
    private GridActionEngine? _grid;
    private int _forwardedAssertionCount;
    private bool _terminalMetricsRecorded;
    private bool _traceWritten;
    private ulong _lastCheckpointTick;
    private int _updateCalls;
    private bool _hasTouchStick;

    public BehaviorIrEngine? Engine => _engine;
    public GridActionEngine? GridEngine => _grid;
    public ulong Tick => _grid?.Tick ?? 0UL;
    public IReadOnlyDictionary<string, long>? Variables => _engine?.Variables;
    public BehaviorIrRunSummary? LastSummary { get; private set; }
    public int DrainedPresentationEventCount { get; private set; }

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
        string? inputStreamPath = null)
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
    }

    public static InputActionMap CreateDefaultInputActions()
    {
        var map = new InputActionMap();
{{bindLines}}        return map;
    }

    // Standard reflection factory consumed by AtlantisGameActivity for Intent-driven runs (Spec 0388 / 0394).
    public static IGameModule CreateFromLaunchArgs(string dataRoot, IReadOnlyDictionary<string, string> args)
    {
        string policy = args.TryGetValue("policy", out string? p) && !string.IsNullOrWhiteSpace(p)
            ? p
            : (OperatingSystem.IsAndroid() ? "Interactive" : "{{defaultPolicy}}");
        string? schedule = args.TryGetValue("schedule", out string? sc) && !string.IsNullOrWhiteSpace(sc) ? sc : null;
        string? inputStream = args.TryGetValue("inputStream", out string? inp) && !string.IsNullOrWhiteSpace(inp) ? inp : null;
        string? traceOut = args.TryGetValue("traceOut", out string? tr) && !string.IsNullOrWhiteSpace(tr) ? tr : null;
        string execSource = args.TryGetValue("executionSource", out string? es) && !string.IsNullOrWhiteSpace(es)
            ? es
            : (OperatingSystem.IsAndroid() ? "android_activity" : "gamehost_windowed");
        bool exitOnComplete = args.TryGetValue("exitOnComplete", out string? eoc) &&
            (string.Equals(eoc, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(eoc, "1", StringComparison.Ordinal));
        Dictionary<ulong, string>? captures = null;
        if (args.TryGetValue("captures", out string? capJson) && !string.IsNullOrWhiteSpace(capJson))
        {
            using JsonDocument doc = JsonDocument.Parse(capJson);
            captures = new Dictionary<ulong, string>();
            foreach (JsonProperty kv in doc.RootElement.EnumerateObject())
            {
                if (ulong.TryParse(kv.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong tick) &&
                    kv.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(kv.Value.GetString()))
                    captures[tick] = kv.Value.GetString()!;
            }
        }
        return new {{m.Name}}Module(dataRoot, policy, traceOut, {{m.Name}}Simulation.DefaultSeed, execSource, exitOnComplete, captures, schedule, inputStream);
    }

    public void EnqueueAction(string actionId, string phase = "pulse")
    {
        if (!string.IsNullOrWhiteSpace(actionId))
            _manualInputQueue.Enqueue(new BehaviorInputEvent((_grid?.Tick ?? 0UL) + 1UL, 0, actionId, 1.0, phase));
    }

    public void EnqueueInputEvent(BehaviorInputEvent ev) => _manualInputQueue.Enqueue(ev);

    public void OnStart(IGameContext ctx)
    {
        _checkpoints.Clear();
        _manualInputQueue.Clear();
        _queuedPresentationEvents.Clear();
        _actorTemplates.Clear();
        _freePool.Clear();
        _liveEnemies.Clear();
        _liveProjectiles.Clear();
        _enemyEmissiveActive.Clear();
        _vfxPrograms.Clear();
        _audioClips.Clear();
        Array.Clear(_prevHeld);
        _defaultTemplate = null;
        _playerSpawned = false;
        _playerEntity = default;
        _playerLastActive = true;
        _playerEmissiveOn = false;
        _coreEntity = default;
        _coreBeaconEntity = default;
        _hasCoreBeaconBase = false;
        _coreFlashTicks = 0;
        _coreEmissiveOn = false;
        _forwardedAssertionCount = 0;
        _terminalMetricsRecorded = false;
        _traceWritten = false;
        _lastCheckpointTick = 0UL;
        _updateCalls = 0;
        DrainedPresentationEventCount = 0;
        LastSummary = null;

        string root = ResolveProjectRoot(_configuredProjectRoot);
        _resolvedProjectRoot = root;
        bool recordDigests = !string.IsNullOrWhiteSpace(_traceOutPath);
        _engine = {{m.Name}}Simulation.CreateEngine(root, _policy, _interactiveMode, _scheduleOverridePath, recordDigests);
        _grid = _engine.GridAction ?? throw new InvalidDataException("Behavior IR v3 module requires gridAction engine.");
        _hasTouchStick = _grid.Config.TouchStick is not null;

        // Bind input stream (explicit CLI override takes precedence, otherwise policy's declared inputStream).
        _resolvedInputStreamSha256 = null;
        string? effectiveInputPath = _inputStreamPath;
        if (string.IsNullOrWhiteSpace(effectiveInputPath) && !_interactiveMode
            && _engine.Document.Policies.TryGetValue(_policy, out BehaviorPolicyDriver? polDef)
            && string.Equals(polDef.Mode, "inputStream", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(polDef.InputStream))
        {
            string candidate = Path.Combine(root, "gameplay", "inputs", $"{polDef.InputStream}.input.json");
            if (!File.Exists(candidate))
                throw new FileNotFoundException($"Policy '{_policy}' input stream not found: '{candidate}'.", candidate);
            effectiveInputPath = candidate;
        }
        if (!string.IsNullOrWhiteSpace(effectiveInputPath))
        {
            _engine.SetInputStream(BehaviorIrEngine.LoadInputStream(effectiveInputPath!));
            _resolvedInputStreamSha256 = BehaviorIrEngine.Sha256FileUtf8LfNoBom(effectiveInputPath!);
        }

        string scenePath = Path.Combine(root, {{m.Name}}Simulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var (renderables, _) = BehaviorIrEngine.LoadSceneMetadataFromSceneTxt(scenePath);
        Dictionary<string, EntityGuid> nodeMap = LoadEntityMapNodeLookup(root);

        if (_engine.Document.Presentation?.ActorMeshes is not null)
        {
            foreach (var kv in _engine.Document.Presentation.ActorMeshes)
            {
                string keyGuid = kv.Value.ToLowerInvariant();
                if (!renderables.TryGetValue(keyGuid, out var assets)) continue;
                if (!AssetGuid.TryParse(assets.MeshGuid, out AssetGuid meshId) || !AssetGuid.TryParse(assets.MaterialGuid, out AssetGuid matId)) continue;
                _actorTemplates[kv.Key] = (meshId, matId);
                _defaultTemplate ??= (meshId, matId);
                if (ctx is not null && EntityGuid.TryParse(keyGuid, out EntityGuid tplEntity) && ctx.World.Exists(tplEntity))
                    ctx.Commands.SetActive(tplEntity, false);
            }
        }

        // Bind destructible wall, core, core beacon, and entry warning entities from IR GUIDs (or entity_map node fallback).
        GridLayoutDef layout = _grid.Config.Grid;
        _wallGuids = new EntityGuid[layout.DestructibleWalls.Count];
        _wallActive = new bool[layout.DestructibleWalls.Count];
        _wallFlashTicks = new int[layout.DestructibleWalls.Count];
        for (int i = 0; i < layout.DestructibleWalls.Count; ++i)
        {
            GridDestructibleWallDef w = layout.DestructibleWalls[i];
            EntityGuid wg = ResolveGridEntityGuid(w.EntityGuid, w.Id is not null ? $"wall_{w.Id}" : $"wall_{w.X}_{w.Y}", nodeMap);
            _wallGuids[i] = wg;
            _wallActive[i] = true;
            if (ctx is not null && !wg.IsNil && ctx.World.Exists(wg))
            {
                ctx.Commands.SetActive(wg, true);
                ctx.World.SetEntityEmissive(wg, null);
            }
        }

        _coreEntity = ResolveGridEntityGuid(layout.Core.EntityGuid, "core", nodeMap);
        _coreBeaconEntity = ResolveGridEntityGuid(layout.Core.BeaconEntityGuid, "core_beacon", nodeMap);
        if (ctx is not null && !_coreBeaconEntity.IsNil && ctx.World.Exists(_coreBeaconEntity))
        {
            _coreBeaconBaseTransform = ctx.World.GetTransform(_coreBeaconEntity);
            _hasCoreBeaconBase = true;
        }

        _entryWarningGuids = new EntityGuid[layout.Entries.Count];
        _entryWarningLit = new bool[layout.Entries.Count];
        for (int i = 0; i < layout.Entries.Count; ++i)
        {
            GridEntryDef e = layout.Entries[i];
            EntityGuid eg = ResolveGridEntityGuid(e.WarningEntityGuid, $"entry_warn_{e.Id}", nodeMap);
            _entryWarningGuids[i] = eg;
            _entryWarningLit[i] = false;
            if (ctx is not null && !eg.IsNil && ctx.World.Exists(eg))
                ctx.World.SetEntityEmissive(eg, null);
        }

        if (ctx is not null)
        {
            RegisterFeedbackAssets(ctx, root);
            SyncPresentationState(ctx);
        }
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_engine is null || _grid is null)
            throw new InvalidOperationException("{{m.Name}}Module.OnFixedTick called before OnStart.");

        int liveCount = 0;
        ulong nextTick = _grid.Tick + 1UL;
        if (context is not null)
            liveCount = CollectConcurrentLiveInputs(context, nextTick, liveCount);
        while (_manualInputQueue.Count > 0 && liveCount < _liveEventScratch.Length)
            _liveEventScratch[liveCount++] = _manualInputQueue.Dequeue();

        ulong tickBefore = _grid.Tick;
        _grid.StepTick(liveCount > 0 ? _liveEventScratch.AsSpan(0, liveCount) : ReadOnlySpan<BehaviorInputEvent>.Empty);

        // Detect clean Restart (triggered via Restart input or external Reset): restore terrain, pool, and event buffers.
        if (_grid.Tick < tickBefore || (_grid.Tick == 0UL && tickBefore > 0UL))
        {
            OnGridResetVisuals(context);
            return;
        }

        if (_grid.ExitRequested && context is not null)
            context.RequestExit();

        // Buffer all simulation presentation events so multi-tick fixed catch-up never drops VFX/Audio before OnUpdate.
        ReadOnlySpan<GridPresentationEvent> emitted = _grid.PendingEvents;
        for (int i = 0; i < emitted.Length; ++i)
        {
            GridPresentationEvent ev = emitted[i];
            if (_queuedPresentationEvents.Count >= MaxQueuedPresentationEvents)
                _queuedPresentationEvents.Dequeue();
            _queuedPresentationEvents.Enqueue(ev);
            if (ev.Kind == GridPresentationEventKind.WallDamaged && (uint)ev.PrimaryId < (uint)_wallFlashTicks.Length)
                _wallFlashTicks[ev.PrimaryId] = 8;
            else if (ev.Kind == GridPresentationEventKind.CoreDamaged)
                _coreFlashTicks = 12;
        }
        _grid.ClearPendingEvents();

        if (context is not null)
            ForwardRuleAssertions(context.Trace);

        ulong t = _grid.Tick;
        if (!string.IsNullOrWhiteSpace(_traceOutPath) && t > _lastCheckpointTick
            && (t % _engine.Document.CheckpointIntervalTicks == 0UL || _grid.IsTerminal || t == _engine.Document.TotalTicks))
        {
            _checkpoints.Add(_engine.CaptureCheckpoint());
            _lastCheckpointTick = t;
        }

        if (context is not null)
            SyncPresentationState(context);

        if (_grid.IsTerminal)
            FinalizeSummaryAndTrace();
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
        if (_engine is null || _grid is null || context is null) return;
        _updateCalls++;
        DrainPresentationEvents(context);
        DrawLiveHud(context);

        if (_updateCalls > 1 && _captureRequests.Count > 0)
        {
            List<ulong>? done = null;
            foreach (var kv in _captureRequests)
            {
                if (_grid.Tick < kv.Key && !_grid.IsTerminal) continue;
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

        if (_exitOnComplete && _grid.IsTerminal && _captureRequests.Count == 0 && _updateCalls > 1)
            context.RequestExit();
    }

    public void OnShutdown(IGameContext context)
    {
        if (context is not null && _grid is not null)
        {
            DrainPresentationEvents(context);
            ForwardRuleAssertions(context.Trace);
        }
        if (_engine is not null && LastSummary is null)
            FinalizeSummaryAndTrace();
        if (context is not null)
        {
            foreach (VfxProgramHandle h in _vfxPrograms.Values)
                if (h.IsValid) context.Vfx.ReleaseProgram(h);
            foreach (AudioClipId c in _audioClips.Values)
                if (c.IsValid) context.Audio.Unload(c);
        }
        _vfxPrograms.Clear();
        _audioClips.Clear();
        _liveEnemies.Clear();
        _liveProjectiles.Clear();
        _freePool.Clear();
        _queuedPresentationEvents.Clear();
        _engine = null;
        _grid = null;
    }

    // Steps offline without GPU until terminal outcome or maxTicks, optionally forwarding ruleAssertions to PlaytestTrace.
    public void RunHeadlessToCompletion(IPlaytestTrace? trace = null)
    {
        OnStart(null!);
        float fixedDt = 1.0f / {{m.Name}}Simulation.TickRateHz;
        ulong maxTicks = _engine!.Document.TotalTicks;
        for (ulong i = 0UL; i < maxTicks && !_grid!.IsTerminal; ++i)
        {
            OnFixedTick(null!, fixedDt);
            if (trace is not null) ForwardRuleAssertions(trace);
        }
        if (trace is not null) ForwardRuleAssertions(trace);
        OnShutdown(null!);
    }

    private int CollectConcurrentLiveInputs(IGameContext context, ulong tick, int count)
    {
        IInputActions actions = context.Actions;
        // Meta inputs are always polled (Pause/Restart/Exit work across Playing, Paused, and Terminal states).
        if (actions.WasActionJustPressed(SemanticActionIds[5]) && count < _liveEventScratch.Length)
            _liveEventScratch[count++] = new BehaviorInputEvent(tick, count, SemanticActionIds[5], 1.0, "press");
        if (actions.WasActionJustPressed(SemanticActionIds[6]) && count < _liveEventScratch.Length)
            _liveEventScratch[count++] = new BehaviorInputEvent(tick, count, SemanticActionIds[6], 1.0, "press");
        if (actions.WasActionJustPressed(SemanticActionIds[7]) && count < _liveEventScratch.Length)
            _liveEventScratch[count++] = new BehaviorInputEvent(tick, count, SemanticActionIds[7], 1.0, "press");

        if (!_interactiveMode) return count;

        // Optional touch virtual thumbstick converted cleanly into cardinal held state.
        int stickDir = -1;
        if (_hasTouchStick)
        {
            Vector2 stick = actions.ReadAxis2D("move_stick");
            float ax = MathF.Abs(stick.X), ay = MathF.Abs(stick.Y);
            if (ax > 0.0f || ay > 0.0f)
                stickDir = ay >= ax ? (stick.Y > 0.0f ? 0 : 2) : (stick.X > 0.0f ? 1 : 3);
        }

        // Concurrent held polling for all 4 cardinal move actions + Fire (never breaks on first action).
        for (int k = 0; k < 5; ++k)
        {
            bool pressed = actions.IsActionPressed(SemanticActionIds[k]) || (k < 4 && stickDir == k);
            if (pressed && !_prevHeld[k] && count < _liveEventScratch.Length)
                _liveEventScratch[count++] = new BehaviorInputEvent(tick, count, SemanticActionIds[k], 1.0, "press");
            else if (!pressed && _prevHeld[k] && count < _liveEventScratch.Length)
                _liveEventScratch[count++] = new BehaviorInputEvent(tick, count, SemanticActionIds[k], 0.0, "release");
            _prevHeld[k] = pressed;
        }
        return count;
    }

    private void OnGridResetVisuals(IGameContext? context)
    {
        _checkpoints.Clear();
        _queuedPresentationEvents.Clear();
        Array.Clear(_prevHeld);
        Array.Clear(_wallFlashTicks);
        _coreFlashTicks = 0;
        _forwardedAssertionCount = 0;
        _terminalMetricsRecorded = false;
        _traceWritten = false;
        _lastCheckpointTick = 0UL;
        LastSummary = null;

        if (context is null) return;
        for (int i = 0; i < _wallGuids.Length; ++i)
        {
            _wallActive[i] = true;
            if (!_wallGuids[i].IsNil && context.World.Exists(_wallGuids[i]))
            {
                context.Commands.SetActive(_wallGuids[i], true);
                context.World.SetEntityEmissive(_wallGuids[i], null);
            }
        }
        for (int i = 0; i < _entryWarningGuids.Length; ++i)
        {
            _entryWarningLit[i] = false;
            if (!_entryWarningGuids[i].IsNil && context.World.Exists(_entryWarningGuids[i]))
                context.World.SetEntityEmissive(_entryWarningGuids[i], null);
        }
        if (!_coreEntity.IsNil && context.World.Exists(_coreEntity))
            context.World.SetEntityEmissive(_coreEntity, null);
        _coreEmissiveOn = false;

        foreach (var kv in _liveEnemies) ReleasePooledEntity(context, kv.Value.Guid, kv.Value.Key);
        _liveEnemies.Clear();
        _enemyEmissiveActive.Clear();
        foreach (var kv in _liveProjectiles) ReleasePooledEntity(context, kv.Value.Guid, kv.Value.Key);
        _liveProjectiles.Clear();
        SyncPresentationState(context);
    }

    private void SyncPresentationState(IGameContext context)
    {
        if (_grid is null) return;
        int batchCount = 0;
        GridActionConfig cfg = _grid.Config;
        double cellSize = cfg.Grid.CellSize;

        // 1. Player tank: exact 4-way yaw + recoil offset along -facing + invulnerability blink/emissive.
        GridPlayerSnapshot ps = _grid.PlayerSnapshot;
        if (_defaultTemplate.HasValue)
        {
            _grid.ToWorldPosition(ps.X, ps.Y, out double px, out double py, out double pz);
            float yaw = GridActionEngine.DirToYawRadians(ps.Dir);
            if (ps.RecoilTicks > 0 && cfg.Player.RecoilTicks > 0)
            {
                float recoilFrac = ps.RecoilTicks / (float)cfg.Player.RecoilTicks;
                float recoilOffset = 0.10f * (float)cellSize * recoilFrac;
                px -= MathF.Sin(yaw) * recoilOffset;
                pz -= MathF.Cos(yaw) * recoilOffset;
            }
            var playerTr = new TransformData(new Vector3((float)px, (float)py, (float)pz), new Vector3(0f, yaw, 0f), Vector3.One);
            bool visible = ps.Alive && (ps.InvulnTicks == 0 || ((_grid.Tick / 4UL) % 2UL == 0UL));
            if (!_playerSpawned)
            {
                string pk = cfg.Player.PresentationKey;
                var tpl = _actorTemplates.TryGetValue(pk, out var found) ? found : _defaultTemplate.Value;
                _playerEntity = context.Commands.Spawn(playerTr, tpl.Mesh, tpl.Material, active: visible);
                _playerEntityKey = pk;
                _playerSpawned = true;
                _playerLastActive = visible;
            }
            else
            {
                if (visible != _playerLastActive)
                {
                    context.Commands.SetActive(_playerEntity, visible);
                    _playerLastActive = visible;
                }
                if (visible) AppendBatchTransform(_playerEntity, playerTr, ref batchCount);
            }
            bool wantInvulnGlow = ps.Alive && ps.InvulnTicks > 0;
            if (wantInvulnGlow != _playerEmissiveOn && !_playerEntity.IsNil)
            {
                context.World.SetEntityEmissive(_playerEntity, wantInvulnGlow ? new Vector3(0.35f, 1.8f, 2.2f) : null);
                _playerEmissiveOn = wantInvulnGlow;
            }
        }

        // 2. Pooled enemy tanks: exact 4-way yaw + aim telegraph / hit-flash emissive.
        ReadOnlySpan<GridEnemyState> enemies = _grid.Enemies;
        for (int i = 0; i < enemies.Length; ++i)
        {
            GridEnemyState e = enemies[i];
            if (e.Active)
            {
                if (!_defaultTemplate.HasValue) continue;
                _grid.ToWorldPosition(e.X, e.Y, out double ex, out double ey, out double ez);
                var tr = new TransformData(new Vector3((float)ex, (float)ey, (float)ez), new Vector3(0f, GridActionEngine.DirToYawRadians(e.Dir), 0f), Vector3.One);
                EntityGuid eg;
                if (_liveEnemies.TryGetValue(i, out var slot))
                {
                    eg = slot.Guid;
                    AppendBatchTransform(eg, tr, ref batchCount);
                }
                else
                {
                    string typeName = _grid.EnemyTypeNames[e.TypeIndex];
                    string presKey = cfg.EnemyTypes[typeName].PresentationKey;
                    eg = AcquirePooledEntity(context, presKey, tr, out bool reused);
                    _liveEnemies[i] = (eg, presKey);
                    if (reused) AppendBatchTransform(eg, tr, ref batchCount);
                }

                bool wantEmissive = e.HitFlashTicks > 0 || e.AimFlashTicks > 0 || e.AiState == GridEnemyAiState.Aim;
                bool hadEmissive = _enemyEmissiveActive.TryGetValue(i, out bool prevEm) && prevEm;
                if (wantEmissive)
                {
                    Vector3 rgb = e.HitFlashTicks > 0 ? new Vector3(2.8f, 2.8f, 2.8f) : new Vector3(2.6f, 0.55f, 0.08f);
                    context.World.SetEntityEmissive(eg, rgb);
                    _enemyEmissiveActive[i] = true;
                }
                else if (hadEmissive)
                {
                    context.World.SetEntityEmissive(eg, null);
                    _enemyEmissiveActive[i] = false;
                }
            }
            else if (_liveEnemies.TryGetValue(i, out var dead))
            {
                if (_enemyEmissiveActive.TryGetValue(i, out bool prevEm) && prevEm)
                {
                    context.World.SetEntityEmissive(dead.Guid, null);
                    _enemyEmissiveActive[i] = false;
                }
                ReleasePooledEntity(context, dead.Guid, dead.Key);
                _liveEnemies.Remove(i);
            }
        }

        // 3. Pooled projectiles: exact 4-way yaw.
        ReadOnlySpan<GridProjectileState> projs = _grid.Projectiles;
        for (int i = 0; i < projs.Length; ++i)
        {
            GridProjectileState p = projs[i];
            if (p.Active)
            {
                if (!_defaultTemplate.HasValue) continue;
                _grid.ToWorldPosition(p.X, p.Y, out double sx, out double sy, out double sz);
                var tr = new TransformData(new Vector3((float)sx, (float)sy + 0.25f, (float)sz), new Vector3(0f, GridActionEngine.DirToYawRadians(p.Dir), 0f), Vector3.One);
                if (_liveProjectiles.TryGetValue(i, out var slot))
                {
                    AppendBatchTransform(slot.Guid, tr, ref batchCount);
                }
                else
                {
                    string presKey = p.IsPlayer ? cfg.Projectiles.Player.PresentationKey : cfg.Projectiles.Enemy.PresentationKey;
                    EntityGuid pg = AcquirePooledEntity(context, presKey, tr, out bool reused);
                    _liveProjectiles[i] = (pg, presKey);
                    if (reused) AppendBatchTransform(pg, tr, ref batchCount);
                }
            }
            else if (_liveProjectiles.TryGetValue(i, out var dead))
            {
                ReleasePooledEntity(context, dead.Guid, dead.Key);
                _liveProjectiles.Remove(i);
            }
        }

        // 4. Destructible walls SetActive + hit-flash emissive.
        ReadOnlySpan<int> wallHps = _grid.WallHps;
        for (int i = 0; i < _wallGuids.Length && i < wallHps.Length; ++i)
        {
            EntityGuid wg = _wallGuids[i];
            if (wg.IsNil || !context.World.Exists(wg)) continue;
            bool shouldBeActive = wallHps[i] > 0;
            if (shouldBeActive != _wallActive[i])
            {
                context.Commands.SetActive(wg, shouldBeActive);
                _wallActive[i] = shouldBeActive;
                if (!shouldBeActive)
                {
                    _wallFlashTicks[i] = 0;
                    context.World.SetEntityEmissive(wg, null);
                }
            }
            if (shouldBeActive && _wallFlashTicks[i] > 0)
            {
                _wallFlashTicks[i]--;
                context.World.SetEntityEmissive(wg, _wallFlashTicks[i] > 0 ? new Vector3(2.4f, 1.2f, 0.35f) : null);
            }
        }

        // 5. Wave entry warning lights SetEntityEmissive blink.
        ulong warnMask = _grid.ActiveWarningEntryMask;
        bool blinkPhase = ((_grid.Tick / 6UL) % 2UL) == 0UL;
        for (int i = 0; i < _entryWarningGuids.Length; ++i)
        {
            EntityGuid eg = _entryWarningGuids[i];
            if (eg.IsNil || !context.World.Exists(eg)) continue;
            bool lit = i < 64 && ((warnMask & (1UL << i)) != 0UL) && blinkPhase;
            if (lit != _entryWarningLit[i])
            {
                context.World.SetEntityEmissive(eg, lit ? new Vector3(3.2f, 0.35f, 0.06f) : null);
                _entryWarningLit[i] = lit;
            }
        }

        // 6. Core damage flash & rotating core beacon.
        if (_coreFlashTicks > 0)
        {
            _coreFlashTicks--;
            bool lit = _coreFlashTicks > 0;
            if (lit != _coreEmissiveOn && !_coreEntity.IsNil && context.World.Exists(_coreEntity))
            {
                context.World.SetEntityEmissive(_coreEntity, lit ? new Vector3(3.4f, 0.2f, 0.15f) : null);
                _coreEmissiveOn = lit;
            }
        }
        if (_hasCoreBeaconBase && !_coreBeaconEntity.IsNil && context.World.Exists(_coreBeaconEntity))
        {
            float spinYaw = _coreBeaconBaseTransform.EulerAnglesRadians.Y + ((float)_grid.Tick * 0.08f);
            var beaconTr = _coreBeaconBaseTransform with { EulerAnglesRadians = new Vector3(_coreBeaconBaseTransform.EulerAnglesRadians.X, spinYaw, _coreBeaconBaseTransform.EulerAnglesRadians.Z) };
            AppendBatchTransform(_coreBeaconEntity, beaconTr, ref batchCount);
        }

        if (batchCount > 0)
            context.World.SetTransforms(_batchGuids.AsSpan(0, batchCount), _batchTransforms.AsSpan(0, batchCount));
    }

    private void RegisterFeedbackAssets(IGameContext ctx, string root)
    {
        foreach (var kv in EventFeedbackAssets)
        {
            if (!string.IsNullOrEmpty(kv.Value.VfxRel) && !_vfxPrograms.ContainsKey(kv.Value.VfxRel!))
            {
                string full = Path.Combine(root, kv.Value.VfxRel!.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full))
                {
                    VfxProgramHandle handle = ctx.Vfx.RegisterProgramAvfx(File.ReadAllBytes(full));
                    if (handle.IsValid) _vfxPrograms[kv.Value.VfxRel!] = handle;
                }
            }
            if (!string.IsNullOrEmpty(kv.Value.AudioRel) && !_audioClips.ContainsKey(kv.Value.AudioRel!))
            {
                string full = Path.Combine(root, kv.Value.AudioRel!.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full))
                {
                    AudioClipId clip = ctx.Audio.LoadWav(full);
                    if (clip.IsValid) _audioClips[kv.Value.AudioRel!] = clip;
                }
            }
        }
    }

    private void DrainPresentationEvents(IGameContext ctx)
    {
        if (_grid is null) return;
        while (_queuedPresentationEvents.Count > 0)
        {
            GridPresentationEvent ev = _queuedPresentationEvents.Dequeue();
            DrainedPresentationEventCount++;
            string kindName = ev.Kind.ToString();
            if (!EventFeedbackAssets.TryGetValue(kindName, out var assets)) continue;
            if (!string.IsNullOrEmpty(assets.VfxRel) && _vfxPrograms.TryGetValue(assets.VfxRel!, out VfxProgramHandle prog) && prog.IsValid)
            {
                _grid.ToWorldPosition(ev.XUnits, ev.YUnits, out double wx, out double wy, out double wz);
                uint seed = (uint)(ev.Tick * 31UL + (ulong)ev.Kind * 7UL + (ulong)(ev.PrimaryId & 0xFFFF));
                ctx.Vfx.PlayOneShot(prog, new Vector3((float)wx, (float)wy + 0.35f, (float)wz), Vector3.UnitY, 1.0f, seed == 0u ? 1u : seed);
            }
            if (!string.IsNullOrEmpty(assets.AudioRel) && _audioClips.TryGetValue(assets.AudioRel!, out AudioClipId clip) && clip.IsValid)
            {
                ctx.Audio.PlaySfx(clip, 0.85f, 1.0f);
            }
        }
    }

    private void ForwardRuleAssertions(IPlaytestTrace trace)
    {
        if (_grid is null || !trace.IsEnabled) return;
        IReadOnlyList<BehaviorRuleAssertionResult> results = _grid.AssertionResults;
        while (_forwardedAssertionCount < results.Count)
        {
            BehaviorRuleAssertionResult a = results[_forwardedAssertionCount++];
            trace.AssertRule(a.Name, a.Passed, a.Detail);
        }
        if (_grid.IsTerminal && !_terminalMetricsRecorded)
        {
            _terminalMetricsRecorded = true;
            trace.RecordMetric("coreHp", _grid.CoreHp);
            trace.RecordMetric("kills", _grid.Kills);
            trace.RecordMetric("score", _grid.Score);
            trace.RecordMetric("wallsBroken", _grid.WallsBroken);
            trace.RecordMetric("firstBreachTick", _grid.FirstBreachTick);
            trace.RecordMetric("reserveLives", _grid.PlayerSnapshot.ReserveLives);
            trace.RecordMetric("terminalTick", _grid.Tick);
            trace.RecordEvent("gridAction.terminal", $"outcome={_grid.Lifecycle};defeatReason={_grid.DefeatReason}");
        }
    }

    private void DrawLiveHud(IGameContext context)
    {
        if (_grid is null) return;
        IHudView hud = context.Hud;
        hud.Clear();
        GridHudDef h = _grid.Config.Hud ?? new GridHudDef();
        var segs = new List<string>(6);
        if (h.ShowWave) segs.Add($"WAVE {_grid.CurrentWaveOneBased}/{_grid.TotalWaves}");
        if (h.ShowEnemies) segs.Add($"ENEMIES={_grid.ActiveEnemyCount}");
        if (h.ShowCoreHp) segs.Add($"CORE={_grid.CoreHp}");
        if (h.ShowLives) segs.Add($"LIVES={_grid.PlayerSnapshot.ReserveLives}");
        if (h.ShowScore) segs.Add($"SCORE={_grid.Score}");

        string header = $"{{m.Name}} [{_policy}] {_grid.Lifecycle.ToString().ToUpperInvariant()} T={_grid.Tick}";
        string stats = string.Join("  ", segs);
        float boxW = MathF.Max(640f, 48f + MathF.Max(header.Length * 12.2f, stats.Length * 11.8f));
        hud.DrawRect(16f, 16f, boxW, 82f, HudColor.PanelDark);
        hud.DrawOutline(16f, 16f, boxW, 82f, 2f, HudColor.AccentCyan);
        hud.DrawText(28f, 26f, header, HudColor.White, 1.5f);
        hud.DrawText(28f, 58f, stats, HudColor.AccentGold, 1.4f);

        if (_grid.Lifecycle is GridActionLifecycleState.Paused or GridActionLifecycleState.Victory or GridActionLifecycleState.Defeat or GridActionLifecycleState.Timeout)
        {
            float vw = hud.ViewportWidth > 0 ? hud.ViewportWidth : 1280f;
            float vh = hud.ViewportHeight > 0 ? hud.ViewportHeight : 720f;
            float pw = 520f, ph = 132f;
            float px = MathF.Floor((vw - pw) * 0.5f), py = MathF.Floor((vh - ph) * 0.5f);
            string title = _grid.Lifecycle switch
            {
                GridActionLifecycleState.Paused => "PAUSED",
                GridActionLifecycleState.Victory => "VICTORY",
                GridActionLifecycleState.Defeat => _grid.DefeatReason == GridActionDefeatReason.CoreDestroyed ? "DEFEAT: CORE DESTROYED" : "DEFEAT: OUT OF LIVES",
                _ => "TIME LIMIT REACHED",
            };
            string hint = _grid.Lifecycle == GridActionLifecycleState.Paused
                ? "[P] RESUME   [ESC] EXIT"
                : "[R] RESTART   [ESC] EXIT";
            hud.DrawRect(px, py, pw, ph, HudColor.PanelDark);
            hud.DrawOutline(px, py, pw, ph, 2f, _grid.Lifecycle == GridActionLifecycleState.Victory ? HudColor.AccentGold : HudColor.AccentCyan);
            hud.DrawText(px + 28f, py + 28f, title, HudColor.White, 1.8f);
            hud.DrawText(px + 28f, py + 76f, hint, HudColor.MutedGray, 1.4f);
        }
    }

    private EntityGuid AcquirePooledEntity(IGameContext ctx, string key, TransformData tr, out bool reused)
    {
        if (_freePool.TryGetValue(key, out Stack<EntityGuid>? stack) && stack.Count > 0)
        {
            EntityGuid g = stack.Pop();
            ctx.Commands.SetActive(g, true);
            reused = true;
            return g;
        }
        var tpl = _actorTemplates.TryGetValue(key, out var found) ? found : _defaultTemplate!.Value;
        reused = false;
        return ctx.Commands.Spawn(tr, tpl.Mesh, tpl.Material, active: true);
    }

    private void ReleasePooledEntity(IGameContext ctx, EntityGuid guid, string key)
    {
        ctx.Commands.SetActive(guid, false);
        if (!_freePool.TryGetValue(key, out Stack<EntityGuid>? stack))
        {
            stack = new Stack<EntityGuid>();
            _freePool[key] = stack;
        }
        stack.Push(guid);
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

    private static Dictionary<string, EntityGuid> LoadEntityMapNodeLookup(string root)
    {
        var map = new Dictionary<string, EntityGuid>(StringComparer.Ordinal);
        string path = Path.Combine(root, "gameplay", "parity", "entity_map.json");
        if (!File.Exists(path)) return map;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("bindings", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("nodeName", out JsonElement n) && item.TryGetProperty("entityGuid", out JsonElement g)
                        && n.ValueKind == JsonValueKind.String && g.ValueKind == JsonValueKind.String
                        && EntityGuid.TryParse(g.GetString()!, out EntityGuid eg))
                        map[n.GetString()!] = eg;
                }
            }
        }
        catch { }
        return map;
    }

    private static EntityGuid ResolveGridEntityGuid(string? explicitGuid, string fallbackNodeName, Dictionary<string, EntityGuid> nodeMap)
    {
        if (!string.IsNullOrWhiteSpace(explicitGuid) && EntityGuid.TryParse(explicitGuid!, out EntityGuid parsed))
            return parsed;
        return nodeMap.TryGetValue(fallbackNodeName, out EntityGuid fromMap) ? fromMap : default;
    }

    private void FinalizeSummaryAndTrace()
    {
        if (_engine is null || _grid is null || _resolvedProjectRoot is null) return;
        Dictionary<string, long> counters = _grid.CaptureCounters();
        if (!_traceWritten && !string.IsNullOrWhiteSpace(_traceOutPath))
        {
            string schedPath = string.IsNullOrWhiteSpace(_scheduleOverridePath)
                ? Path.Combine(_resolvedProjectRoot, "gameplay", "schedules", "baseline.schedule.json")
                : Path.GetFullPath(_scheduleOverridePath);
            string protPath = Path.Combine(_resolvedProjectRoot, "gameplay", "protection", "baseline.protection.json");
            string scenePath = Path.Combine(_resolvedProjectRoot, {{m.Name}}Simulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
            string irPath = Path.Combine(_resolvedProjectRoot, {{m.Name}}Simulation.BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar));
            string importRecPath = Path.Combine(_resolvedProjectRoot, "gameplay", "parity", "import_record.json");
            string? importRecSha = File.Exists(importRecPath) ? BehaviorIrEngine.Sha256FileUtf8LfNoBom(importRecPath) : null;

            var finalBuf = new StringBuilder(_checkpoints.Count * 76);
            var jsonCps = new List<object>(_checkpoints.Count);
            foreach (BehaviorIrCheckpoint cp in _checkpoints)
            {
                finalBuf.Append(cp.Tick.ToString(CultureInfo.InvariantCulture)).Append(':').Append(cp.StateDigest).Append('\n');
                jsonCps.Add(new
                {
                    tick = cp.Tick,
                    stateDigest = cp.StateDigest,
                    rollingDigest = cp.RollingDigest,
                    counters = cp.Counters,
                    entities = cp.Entities.Select(static e => new { entityGuid = e.EntityGuid, position = e.Position, active = e.Active }).ToArray(),
                });
            }
            string finalDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(finalBuf.ToString()))).ToLowerInvariant();
            string outcomeStr = _grid.Lifecycle.ToString();
            string defeatStr = _grid.DefeatReason.ToString();

            var traceDoc = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["schema"] = "atlantis.parity_trace/2",
                ["prototypeName"] = {{m.Name}}Simulation.PrototypeName,
                ["policy"] = _policy,
                ["tickRateHz"] = _engine.Document.TickRateHz,
                ["totalTicks"] = _engine.Document.TotalTicks,
                ["terminalTick"] = _grid.Tick,
                ["outcome"] = outcomeStr,
                ["defeatReason"] = defeatStr,
                ["seed"] = _seed,
                ["executionSource"] = _executionSource,
                ["importRecordSha256"] = importRecSha,
                ["scheduleSha256"] = BehaviorIrEngine.Sha256FileUtf8LfNoBom(schedPath),
                ["protectionSha256"] = BehaviorIrEngine.Sha256FileUtf8LfNoBom(protPath),
                ["sceneSha256"] = BehaviorIrEngine.Sha256FileUtf8LfNoBom(scenePath),
                ["behaviorIrSha256"] = BehaviorIrEngine.Sha256FileUtf8LfNoBom(irPath),
                ["tickDigests"] = _grid.TickDigests,
                ["checkpoints"] = jsonCps,
                ["finalDigest"] = finalDigest,
                ["assertions"] = _grid.AssertionResults.Select(static a => new
                {
                    name = a.Name, tick = a.Tick, passed = a.Passed, metric = a.Metric,
                    actual = a.Actual, op = a.Op, expected = a.Expected, detail = a.Detail,
                }).ToArray(),
            };
            if (_resolvedInputStreamSha256 is not null)
                traceDoc["inputStreamSha256"] = _resolvedInputStreamSha256;

            string fullOut = Path.GetFullPath(_traceOutPath!);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            File.WriteAllText(fullOut, JsonSerializer.Serialize(traceDoc, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
            _traceWritten = true;
            LastSummary = new BehaviorIrRunSummary(_policy, finalDigest, _grid.Tick, counters, DigestRecorded: true);
            return;
        }
        LastSummary = new BehaviorIrRunSummary(_policy, _grid.RecordsTickDigests ? _grid.RollingDigest : null, _grid.Tick, counters, DigestRecorded: _grid.RecordsTickDigests);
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

    internal static string BuildLauncherProgramCs(PrototypeManifest m, string entrySceneRel) => $$"""
#nullable enable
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

// Standalone zero-Authoring v3 gridAction launcher supporting live GameHost, offline --headless-run,
// --trace-json (atlantis.playtest_trace/1), and --fail-on-assertion (Spec 0394 R6-R7).
public static class Program
{
    public static int Main(string[] args)
    {
        bool headlessRun = false;
        bool exitOnComplete = false;
        string policy = "Interactive";
        string? traceOut = null;
        string? projectRoot = FindProjectRoot();
        string? scheduleOverride = null;
        string? inputStreamPath = null;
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
            else if (a == "--trace-json" && i + 1 < args.Length) hostOpts.PlaytestTracePath = args[++i];
            else if (a == "--fail-on-assertion") hostOpts.FailOnAssertionFailure = true;
            else if (a == "--schedule" && i + 1 < args.Length) scheduleOverride = args[++i];
            else if (a == "--input-stream" && i + 1 < args.Length) inputStreamPath = args[++i];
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

        LoadHostDefaults(projectRoot, hostOpts);

        if (headlessRun)
        {
            try
            {
                if (string.Equals(policy, "all", StringComparison.OrdinalIgnoreCase))
                {
                    string outDir = traceOut ?? Path.Combine(projectRoot, ".atlantis", "headless_traces");
                    BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(projectRoot, {{m.Name}}Simulation.BehaviorIrRelativePath.Replace('/', Path.DirectorySeparatorChar)));
                    var runs = new List<BehaviorIrRunSummary>(ir.Policies.Count);
                    var combinedTrace = new PlaytestTrace();
                    ulong totalTicksSum = 0UL;
                    foreach (string pol in ir.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal))
                    {
                        string polTrace = Path.Combine(outDir, $"{pol}.trace.json");
                        var mod = new {{m.Name}}Module(projectRoot, pol, polTrace, seed, "offline_module", false, null, scheduleOverride, inputStreamPath);
                        mod.RunHeadlessToCompletion(combinedTrace);
                        runs.Add(mod.LastSummary ?? throw new InvalidDataException($"Policy '{pol}' produced no summary."));
                        totalTicksSum += mod.LastSummary.TotalTicks;
                    }
                    int exitCode = hostOpts.FailOnAssertionFailure && combinedTrace.FailedAssertionCount > 0 ? GameHost.ExitGameplayError : GameHost.ExitOk;
                    if (!string.IsNullOrWhiteSpace(hostOpts.PlaytestTracePath))
                        combinedTrace.BuildReport(hostOpts.ApplicationName, hostOpts.SceneGuid, totalTicksSum, exitCode).Save(hostOpts.PlaytestTracePath!);
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = exitCode == 0, prototype = "{{m.Name}}", runs, failedAssertions = combinedTrace.FailedAssertionCount }));
                    return exitCode;
                }
                else
                {
                    var playtestTrace = new PlaytestTrace();
                    var mod = new {{m.Name}}Module(projectRoot, policy, traceOut, seed, "offline_module", false, null, scheduleOverride, inputStreamPath);
                    mod.RunHeadlessToCompletion(playtestTrace);
                    int exitCode = hostOpts.FailOnAssertionFailure && playtestTrace.FailedAssertionCount > 0 ? GameHost.ExitGameplayError : GameHost.ExitOk;
                    if (!string.IsNullOrWhiteSpace(hostOpts.PlaytestTracePath))
                        playtestTrace.BuildReport(hostOpts.ApplicationName, hostOpts.SceneGuid, mod.LastSummary?.TotalTicks ?? 0UL, exitCode).Save(hostOpts.PlaytestTracePath!);
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = exitCode == 0, prototype = "{{m.Name}}", summary = mod.LastSummary, failedAssertions = playtestTrace.FailedAssertionCount }));
                    return exitCode;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[{{m.Name}}] Headless run failed: {ex.Message}");
                return GameHost.ExitGameplayError;
            }
        }

        if (string.Equals(policy, "all", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("[{{m.Name}}] --policy all is only supported with --headless-run.");
            return GameHost.ExitInitOrConfigError;
        }

        string execSource = hostOpts.Headless ? "gamehost_headless" : "gamehost_windowed";
        var liveMod = new {{m.Name}}Module(projectRoot, policy, traceOut, seed, execSource, exitOnComplete, captures, scheduleOverride, inputStreamPath);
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
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Atlantis.Engine;

// Pure-managed, path-contained Android Intent launch contract testable on desktop CI (Spec 0388 R1 / ADR 0414 D1).
public sealed class AndroidLaunchConfig
{
    public const string ExtraConfigJson = "atlantis_config_json";
    public const string ExtraMode = "atlantis_mode";
    public const string ExtraPolicy = "atlantis_policy";
    public const string ExtraWorkload = "atlantis_workload";
    public const string ExtraSchedule = "atlantis_schedule";
    public const string ExtraInputStream = "atlantis_input_stream";
    public const string ExtraHeadless = "atlantis_headless";
    public const string ExtraWidth = "atlantis_width";
    public const string ExtraHeight = "atlantis_height";
    public const string ExtraReplay = "atlantis_replay";
    public const string ExtraExitOnComplete = "atlantis_exit_on_complete";
    public const string ExtraMaxFrames = "atlantis_max_frames";
    public const string ExtraValidation = "atlantis_validation";
    public const string ExtraTraceOut = "atlantis_trace_out";
    public const string ExtraWorkloadReport = "atlantis_workload_report";
    public const string ExtraTimingJson = "atlantis_timing_json";
    public const string ExtraSoakCycles = "atlantis_soak_cycles";
    public const string ExtraSoakSeconds = "atlantis_soak_seconds";
    public const string ExtraSoakReport = "atlantis_soak_report";
    public const string ExtraCaptures = "atlantis_captures";
    public const string ExtraO1BenchOut = "atlantis_o1_bench_out";
    public const string ExtraO1Warmup = "atlantis_o1_warmup";
    public const string ExtraO1Runs = "atlantis_o1_runs";
    public const string ExtraDoneMarker = "atlantis_done_marker";

    public static readonly string[] KnownExtraKeys =
    {
        ExtraConfigJson, ExtraMode, ExtraPolicy, ExtraWorkload, ExtraSchedule, ExtraInputStream,
        ExtraHeadless, ExtraWidth, ExtraHeight, ExtraReplay, ExtraExitOnComplete, ExtraMaxFrames,
        ExtraValidation, ExtraTraceOut, ExtraWorkloadReport, ExtraTimingJson,
        ExtraSoakCycles, ExtraSoakSeconds, ExtraSoakReport, ExtraCaptures,
        ExtraO1BenchOut, ExtraO1Warmup, ExtraO1Runs, ExtraDoneMarker,
    };

    public bool IsAutomated { get; private set; }
    public string Mode { get; private set; } = "host";
    public string? Policy { get; private set; }
    public string? Workload { get; private set; }
    public string? SchedulePath { get; private set; }
    public string? InputStreamPath { get; private set; }
    public bool? Headless { get; private set; }
    public uint? Width { get; private set; }
    public uint? Height { get; private set; }
    public string? ReplayPath { get; private set; }
    public bool? ExitOnComplete { get; private set; }
    public int? MaxFrames { get; private set; }
    public bool? EnableValidationLayers { get; private set; }
    public string? TraceOutPath { get; private set; }
    public string? WorkloadReportPath { get; private set; }
    public string? TimingJsonPath { get; private set; }
    public int? SoakCycles { get; private set; }
    public double? SoakSeconds { get; private set; }
    public string? SoakReportPath { get; private set; }
    public IReadOnlyDictionary<ulong, string> Captures => _captures;
    public string? O1BenchOutPath { get; private set; }
    public int? O1Warmup { get; private set; }
    public int? O1Runs { get; private set; }
    public string? DoneMarkerPath { get; private set; }

    private readonly Dictionary<ulong, string> _captures = new();

    public bool HasModuleOverrides =>
        IsAutomated && (
            !string.Equals(Mode, "host", StringComparison.Ordinal) ||
            Policy is not null || Workload is not null || SchedulePath is not null ||
            InputStreamPath is not null || ExitOnComplete.HasValue || TraceOutPath is not null ||
            WorkloadReportPath is not null || SoakCycles.HasValue || SoakSeconds.HasValue ||
            SoakReportPath is not null || _captures.Count > 0 || O1BenchOutPath is not null ||
            Width.HasValue || Height.HasValue);

    public static AndroidLaunchConfig Parse(
        IReadOnlyDictionary<string, string?>? extras,
        string filesDir,
        string? externalFilesDir = null)
    {
        if (string.IsNullOrWhiteSpace(filesDir))
            throw new ArgumentException("filesDir must be non-empty.", nameof(filesDir));

        var cfg = new AndroidLaunchConfig();
        if (extras is null || extras.Count == 0)
            return cfg;

        var allowedRoots = BuildAllowedRoots(filesDir, externalFilesDir);
        string defaultBase = !string.IsNullOrWhiteSpace(externalFilesDir)
            ? NormalizeDirRoot(externalFilesDir!)
            : NormalizeDirRoot(filesDir);

        bool sawAnyKnown = false;
        if (TryGetNonEmpty(extras, ExtraConfigJson, out string? configPathRaw))
        {
            sawAnyKnown = true;
            string configPath = ResolveContainedPath(configPathRaw!, defaultBase, allowedRoots, ExtraConfigJson);
            if (!File.Exists(configPath))
                throw new FileNotFoundException($"Launch config JSON not found: '{configPath}'.", configPath);
            ApplyJsonConfig(cfg, File.ReadAllText(configPath), defaultBase, allowedRoots);
        }

        foreach (string key in KnownExtraKeys)
        {
            if (string.Equals(key, ExtraConfigJson, StringComparison.Ordinal)) continue;
            if (!TryGetNonEmpty(extras, key, out string? val)) continue;
            sawAnyKnown = true;
            ApplySingleExtra(cfg, key, val!, defaultBase, allowedRoots);
        }

        cfg.IsAutomated = sawAnyKnown;
        Validate(cfg);
        return cfg;
    }

    public void ApplyToHostOptions(GameHostOptions options)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));
        if (!IsAutomated) return;
        if (Headless.HasValue) options.Headless = Headless.Value;
        if (Width.HasValue && Height.HasValue)
        {
            options.HeadlessWidth = Width.Value;
            options.HeadlessHeight = Height.Value;
        }
        if (!string.IsNullOrWhiteSpace(ReplayPath)) options.PlaybackReplayPath = ReplayPath;
        if (MaxFrames.HasValue) options.MaxFrames = MaxFrames.Value;
        if (EnableValidationLayers.HasValue) options.EnableValidationLayers = EnableValidationLayers.Value;
        if (!string.IsNullOrWhiteSpace(TimingJsonPath)) options.TimingReportPath = TimingJsonPath;
    }

    public IReadOnlyDictionary<string, string> BuildModuleArgs(GameHostOptions? effectiveOptions = null)
    {
        bool isHeadless = effectiveOptions?.Headless ?? Headless ?? false;
        uint vpW = Width ?? (effectiveOptions is not null && effectiveOptions.HeadlessWidth > 0 ? effectiveOptions.HeadlessWidth : 1280u);
        uint vpH = Height ?? (effectiveOptions is not null && effectiveOptions.HeadlessHeight > 0 ? effectiveOptions.HeadlessHeight : 720u);

        var d = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["mode"] = Mode,
            // Non-spoofable provenance derived strictly from host execution mode (ADR 0411 D1 / ADR 0414 D1).
            ["executionSource"] = isHeadless ? "android_headless" : "android_activity",
            ["viewportWidth"] = vpW.ToString(CultureInfo.InvariantCulture),
            ["viewportHeight"] = vpH.ToString(CultureInfo.InvariantCulture),
        };
        if (Policy is not null) d["policy"] = Policy;
        if (Workload is not null) d["workload"] = Workload;
        if (SchedulePath is not null) d["schedule"] = SchedulePath;
        if (InputStreamPath is not null) d["inputStream"] = InputStreamPath;
        if (ExitOnComplete.HasValue) d["exitOnComplete"] = ExitOnComplete.Value ? "true" : "false";
        if (TraceOutPath is not null) d["traceOut"] = TraceOutPath;
        if (WorkloadReportPath is not null) d["workloadReport"] = WorkloadReportPath;
        if (SoakCycles.HasValue) d["soakCycles"] = SoakCycles.Value.ToString(CultureInfo.InvariantCulture);
        if (SoakSeconds.HasValue) d["soakSeconds"] = SoakSeconds.Value.ToString("R", CultureInfo.InvariantCulture);
        if (SoakReportPath is not null) d["soakReport"] = SoakReportPath;
        if (O1BenchOutPath is not null) d["o1BenchOut"] = O1BenchOutPath;
        if (O1Warmup.HasValue) d["o1Warmup"] = O1Warmup.Value.ToString(CultureInfo.InvariantCulture);
        if (O1Runs.HasValue) d["o1Runs"] = O1Runs.Value.ToString(CultureInfo.InvariantCulture);
        if (_captures.Count > 0)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                foreach (KeyValuePair<ulong, string> kv in _captures)
                    w.WriteString(kv.Key.ToString(CultureInfo.InvariantCulture), kv.Value);
                w.WriteEndObject();
            }
            d["captures"] = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }
        return d;
    }

    public static string ResolveContainedPath(
        string rawPath,
        string defaultBaseDir,
        IReadOnlyList<string> allowedRoots,
        string fieldName)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.IndexOf('\0') >= 0)
            throw new UnauthorizedAccessException($"Invalid empty or NUL path for '{fieldName}'.");

        string candidate = rawPath.Trim();
        // Map Android /sdcard/ alias to /storage/emulated/0/ only when an allowed root lives under /storage/emulated/0/.
        if (candidate.StartsWith("/sdcard/", StringComparison.Ordinal))
        {
            for (int i = 0; i < allowedRoots.Count; ++i)
            {
                if (allowedRoots[i].StartsWith("/storage/emulated/0/", StringComparison.Ordinal))
                {
                    candidate = "/storage/emulated/0/" + candidate.Substring("/sdcard/".Length);
                    break;
                }
            }
        }

        string full = Path.IsPathRooted(candidate)
            ? Path.GetFullPath(candidate)
            : Path.GetFullPath(Path.Combine(defaultBaseDir, candidate));

        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (int i = 0; i < allowedRoots.Count; ++i)
        {
            string root = allowedRoots[i];
            if (full.StartsWith(root, cmp))
                return full;
        }
        throw new UnauthorizedAccessException(
            $"Path '{rawPath}' for '{fieldName}' resolves outside app-scoped storage roots.");
    }

    private static List<string> BuildAllowedRoots(string filesDir, string? externalFilesDir)
    {
        var roots = new List<string>(2) { NormalizeDirRoot(filesDir) };
        if (!string.IsNullOrWhiteSpace(externalFilesDir))
        {
            string ext = NormalizeDirRoot(externalFilesDir!);
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(roots[0], ext, cmp))
                roots.Add(ext);
        }
        return roots;
    }

    private static string NormalizeDirRoot(string dir)
    {
        string full = Path.GetFullPath(dir);
        return full.EndsWith(Path.DirectorySeparatorChar) || full.EndsWith(Path.AltDirectorySeparatorChar)
            ? full
            : full + Path.DirectorySeparatorChar;
    }

    private static bool TryGetNonEmpty(IReadOnlyDictionary<string, string?> extras, string key, out string? value)
    {
        if (extras.TryGetValue(key, out string? raw) && !string.IsNullOrWhiteSpace(raw))
        {
            value = raw.Trim();
            return true;
        }
        value = null;
        return false;
    }

    private static void ApplyJsonConfig(
        AndroidLaunchConfig cfg,
        string json,
        string defaultBase,
        IReadOnlyList<string> allowedRoots)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Launch config JSON root must be a JSON object.");

        foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
        {
            string name = prop.Name;
            if (string.Equals(name, "captures", StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty cp in prop.Value.EnumerateObject())
                {
                    if (!ulong.TryParse(cp.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong tick))
                        throw new InvalidDataException($"Invalid capture tick '{cp.Name}' in launch config JSON.");
                    string? rawPath = cp.Value.ValueKind == JsonValueKind.String ? cp.Value.GetString() : null;
                    cfg._captures[tick] = ResolveContainedPath(rawPath ?? string.Empty, defaultBase, allowedRoots, $"captures[{tick}]");
                }
                continue;
            }

            string? normalizedKey = MapJsonFieldToExtraKey(name);
            if (normalizedKey is null || prop.Value.ValueKind == JsonValueKind.Null) continue;
            string strVal = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => prop.Value.GetRawText(),
                _ => throw new InvalidDataException($"Unsupported JSON value type for '{name}'."),
            };
            if (!string.IsNullOrWhiteSpace(strVal))
                ApplySingleExtra(cfg, normalizedKey, strVal.Trim(), defaultBase, allowedRoots);
        }
    }

    private static string? MapJsonFieldToExtraKey(string field) => field switch
    {
        "mode" or ExtraMode => ExtraMode,
        "policy" or ExtraPolicy => ExtraPolicy,
        "workload" or ExtraWorkload => ExtraWorkload,
        "schedule" or ExtraSchedule => ExtraSchedule,
        "inputStream" or "input_stream" or ExtraInputStream => ExtraInputStream,
        "headless" or ExtraHeadless => ExtraHeadless,
        "width" or ExtraWidth => ExtraWidth,
        "height" or ExtraHeight => ExtraHeight,
        "replay" or ExtraReplay => ExtraReplay,
        "exitOnComplete" or "exit_on_complete" or ExtraExitOnComplete => ExtraExitOnComplete,
        "maxFrames" or "max_frames" or ExtraMaxFrames => ExtraMaxFrames,
        "validation" or ExtraValidation => ExtraValidation,
        "traceOut" or "trace_out" or ExtraTraceOut => ExtraTraceOut,
        "workloadReport" or "workload_report" or ExtraWorkloadReport => ExtraWorkloadReport,
        "timingJson" or "timing_json" or ExtraTimingJson => ExtraTimingJson,
        "soakCycles" or "soak_cycles" or ExtraSoakCycles => ExtraSoakCycles,
        "soakSeconds" or "soak_seconds" or ExtraSoakSeconds => ExtraSoakSeconds,
        "soakReport" or "soak_report" or ExtraSoakReport => ExtraSoakReport,
        "captures" or ExtraCaptures => ExtraCaptures,
        "o1BenchOut" or "o1_bench_out" or ExtraO1BenchOut => ExtraO1BenchOut,
        "o1Warmup" or "o1_warmup" or ExtraO1Warmup => ExtraO1Warmup,
        "o1Runs" or "o1_runs" or ExtraO1Runs => ExtraO1Runs,
        "doneMarker" or "done_marker" or ExtraDoneMarker => ExtraDoneMarker,
        _ => null,
    };

    private static void ApplySingleExtra(
        AndroidLaunchConfig cfg,
        string key,
        string val,
        string defaultBase,
        IReadOnlyList<string> allowedRoots)
    {
        switch (key)
        {
            case ExtraMode:
                string mode = val.ToLowerInvariant();
                if (mode is not ("host" or "o1_bench"))
                    throw new InvalidDataException($"Unsupported {ExtraMode} '{val}' (expected 'host' or 'o1_bench').");
                cfg.Mode = mode;
                break;
            case ExtraPolicy: cfg.Policy = val; break;
            case ExtraWorkload: cfg.Workload = val; break;
            case ExtraSchedule: cfg.SchedulePath = ResolveContainedPath(val, defaultBase, allowedRoots, key); break;
            case ExtraInputStream: cfg.InputStreamPath = ResolveContainedPath(val, defaultBase, allowedRoots, key); break;
            case ExtraHeadless: cfg.Headless = ParseBool(val, key); break;
            case ExtraWidth: cfg.Width = ParseDimension(val, key); break;
            case ExtraHeight: cfg.Height = ParseDimension(val, key); break;
            case ExtraReplay: cfg.ReplayPath = ResolveContainedPath(val, defaultBase, allowedRoots, key); break;
            case ExtraExitOnComplete: cfg.ExitOnComplete = ParseBool(val, key); break;
            case ExtraMaxFrames:
                if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mf) || mf <= 0)
                    throw new InvalidDataException($"Invalid {key} '{val}'.");
                cfg.MaxFrames = mf;
                break;
            case ExtraValidation: cfg.EnableValidationLayers = ParseBool(val, key); break;
            case ExtraTraceOut: cfg.TraceOutPath = ResolveContainedPath(val, defaultBase, allowedRoots, key); break;
            case ExtraWorkloadReport: cfg.WorkloadReportPath = ResolveContainedPath(val, defaultBase, allowedRoots, key); break;
            case ExtraTimingJson: cfg.TimingJsonPath = ResolveContainedPath(val, defaultBase, allowedRoots, key); break;
            case ExtraSoakCycles:
                if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sc) || sc < 0)
                    throw new InvalidDataException($"Invalid {key} '{val}'.");
                cfg.SoakCycles = sc;
                break;
            case ExtraSoakSeconds:
                if (!double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double ss) || double.IsNaN(ss) || double.IsInfinity(ss) || ss < 0.0)
                    throw new InvalidDataException($"Invalid {key} '{val}'.");
                cfg.SoakSeconds = ss;
                break;
            case ExtraSoakReport: cfg.SoakReportPath = ResolveContainedPath(val, defaultBase, allowedRoots, key); break;
            case ExtraCaptures:
                ParseCaptureList(cfg, val, defaultBase, allowedRoots);
                break;
            case ExtraO1BenchOut: cfg.O1BenchOutPath = ResolveContainedPath(val, defaultBase, allowedRoots, key); break;
            case ExtraO1Warmup:
                if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) || w < 0)
                    throw new InvalidDataException($"Invalid {key} '{val}'.");
                cfg.O1Warmup = w;
                break;
            case ExtraO1Runs:
                if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) || r <= 0)
                    throw new InvalidDataException($"Invalid {key} '{val}'.");
                cfg.O1Runs = r;
                break;
            case ExtraDoneMarker: cfg.DoneMarkerPath = ResolveContainedPath(val, defaultBase, allowedRoots, key); break;
        }
    }

    private static void ParseCaptureList(
        AndroidLaunchConfig cfg,
        string spec,
        string defaultBase,
        IReadOnlyList<string> allowedRoots)
    {
        string[] items = spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < items.Length; ++i)
        {
            int eq = items[i].IndexOf('=');
            if (eq <= 0 || eq == items[i].Length - 1)
                throw new InvalidDataException($"Invalid capture spec '{items[i]}' (expected '<tick>=<path>').");
            string tickStr = items[i].Substring(0, eq).Trim();
            string pathStr = items[i].Substring(eq + 1).Trim();
            if (!ulong.TryParse(tickStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong tick))
                throw new InvalidDataException($"Invalid capture tick '{tickStr}'.");
            cfg._captures[tick] = ResolveContainedPath(pathStr, defaultBase, allowedRoots, $"captures[{tick}]");
        }
    }

    private static bool ParseBool(string val, string key) => val.ToLowerInvariant() switch
    {
        "1" or "true" or "yes" => true,
        "0" or "false" or "no" => false,
        _ => throw new InvalidDataException($"Invalid boolean '{val}' for '{key}'."),
    };

    private static uint ParseDimension(string val, string key)
    {
        if (!uint.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint dim) || dim == 0u || dim > 16384u)
            throw new InvalidDataException($"Invalid dimension '{val}' for '{key}' (expected 1..16384).");
        return dim;
    }

    private static void Validate(AndroidLaunchConfig cfg)
    {
        if (cfg.Width.HasValue != cfg.Height.HasValue)
            throw new InvalidDataException("Width and height must both be specified when overriding viewport dimensions.");
    }
}

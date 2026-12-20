using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public enum PlaytestTraceRecordKind : byte
{
    Event = 0,
    Assertion = 1,
    Metric = 2,
}

public readonly record struct PlaytestTraceEntry(
    ulong Tick,
    double ElapsedSeconds,
    PlaytestTraceRecordKind Kind,
    string Name,
    bool Passed,
    string Detail,
    double Value);

// Structured Phase 02 playtest event, metric, and rule-assertion recorder on IGameContext.Trace (Spec 0233 R1).
public interface IPlaytestTrace
{
    bool IsEnabled { get; }
    int FailedAssertionCount { get; }
    void RecordEvent(string name, string detail = "");
    void RecordMetric(string name, double value, string detail = "");
    bool AssertRule(string ruleName, bool condition, string detail = "");
    // Records a semantic UI action along with its actual hit-tested node id (Spec 0238 R3).
    void RecordUiAction(string actionId, string hitNodeId, string detail = "") =>
        RecordEvent($"ui.action:{actionId}", string.IsNullOrEmpty(detail) ? $"hit={hitNodeId}" : $"hit={hitNodeId}; {detail}");
}

// Zero-allocation no-op playtest trace used whenever tracing is disabled (Spec 0233 R1).
public sealed class EmptyPlaytestTrace : IPlaytestTrace
{
    public static readonly EmptyPlaytestTrace Instance = new();
    private EmptyPlaytestTrace() { }

    public bool IsEnabled => false;
    public int FailedAssertionCount => 0;
    public void RecordEvent(string name, string detail = "") { }
    public void RecordMetric(string name, double value, string detail = "") { }
    public bool AssertRule(string ruleName, bool condition, string detail = "") => condition;
    public void RecordUiAction(string actionId, string hitNodeId, string detail = "") { }
}

// Active deterministic playtest trace capturing tick-indexed events, metrics, and assertions (Spec 0233 R1).
public sealed class PlaytestTrace : IPlaytestTrace
{
    private readonly List<PlaytestTraceEntry> _entries = new(32);
    private ulong _currentTick;
    private double _currentElapsedSeconds;
    private int _eventsCount;
    private int _assertionsCount;
    private int _metricsCount;
    private int _failedAssertionCount;

    public bool IsEnabled => true;
    public int FailedAssertionCount => _failedAssertionCount;
    public IReadOnlyList<PlaytestTraceEntry> Entries => _entries;

    internal void SetClock(ulong tick, double elapsedSeconds)
    {
        _currentTick = tick;
        _currentElapsedSeconds = elapsedSeconds;
    }

    public void RecordEvent(string name, string detail = "")
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Event name is required.", nameof(name));
        _eventsCount++;
        _entries.Add(new PlaytestTraceEntry(
            _currentTick, _currentElapsedSeconds, PlaytestTraceRecordKind.Event, name, true, detail ?? string.Empty, 0.0));
    }

    public void RecordMetric(string name, double value, string detail = "")
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Metric name is required.", nameof(name));
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        _metricsCount++;
        _entries.Add(new PlaytestTraceEntry(
            _currentTick, _currentElapsedSeconds, PlaytestTraceRecordKind.Metric, name, true, detail ?? string.Empty, value));
    }

    public bool AssertRule(string ruleName, bool condition, string detail = "")
    {
        if (string.IsNullOrWhiteSpace(ruleName)) throw new ArgumentException("Rule name is required.", nameof(ruleName));
        _assertionsCount++;
        if (!condition) _failedAssertionCount++;
        _entries.Add(new PlaytestTraceEntry(
            _currentTick, _currentElapsedSeconds, PlaytestTraceRecordKind.Assertion, ruleName, condition, detail ?? string.Empty, 0.0));
        return condition;
    }

    public void RecordUiAction(string actionId, string hitNodeId, string detail = "") =>
        RecordEvent($"ui.action:{actionId}", string.IsNullOrEmpty(detail) ? $"hit={hitNodeId}" : $"hit={hitNodeId}; {detail}");

    public void Reset()
    {
        _entries.Clear();
        _currentTick = 0;
        _currentElapsedSeconds = 0.0;
        _eventsCount = 0;
        _assertionsCount = 0;
        _metricsCount = 0;
        _failedAssertionCount = 0;
    }

    public PlaytestTraceReport BuildReport(string applicationName, AssetGuid sceneGuid, ulong fixedTicks, int exitCode = 0)
    {
        return new PlaytestTraceReport(
            Schema: PlaytestTraceReport.SchemaId,
            ApplicationName: applicationName ?? string.Empty,
            SceneGuid: sceneGuid,
            FixedTicks: fixedTicks,
            ExitCode: exitCode,
            AllAssertionsPassed: _failedAssertionCount == 0,
            FailedAssertionCount: _failedAssertionCount,
            EventsCount: _eventsCount,
            AssertionsCount: _assertionsCount,
            MetricsCount: _metricsCount,
            Entries: _entries.ToArray());
    }
}

// Immutable playtest trace report serialized as atlantis.playtest_trace/1 (Spec 0233 R1).
public sealed record PlaytestTraceReport(
    string Schema,
    string ApplicationName,
    AssetGuid SceneGuid,
    ulong FixedTicks,
    int ExitCode,
    bool AllAssertionsPassed,
    int FailedAssertionCount,
    int EventsCount,
    int AssertionsCount,
    int MetricsCount,
    IReadOnlyList<PlaytestTraceEntry> Entries)
{
    public const string SchemaId = "atlantis.playtest_trace/1";

    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("schema", Schema);
            w.WriteString("applicationName", ApplicationName);
            w.WriteString("sceneGuid", SceneGuid.ToString());
            w.WriteNumber("fixedTicks", FixedTicks);
            w.WriteNumber("exitCode", ExitCode);
            w.WriteBoolean("allAssertionsPassed", AllAssertionsPassed);
            w.WriteNumber("failedAssertionCount", FailedAssertionCount);
            w.WriteNumber("eventsCount", EventsCount);
            w.WriteNumber("assertionsCount", AssertionsCount);
            w.WriteNumber("metricsCount", MetricsCount);
            w.WriteStartArray("entries");
            for (int i = 0; i < Entries.Count; ++i)
            {
                PlaytestTraceEntry e = Entries[i];
                w.WriteStartObject();
                w.WriteNumber("tick", e.Tick);
                w.WriteNumber("elapsedSeconds", Math.Round(e.ElapsedSeconds, 6));
                w.WriteString("kind", e.Kind.ToString());
                w.WriteString("name", e.Name);
                if (e.Kind == PlaytestTraceRecordKind.Assertion) w.WriteBoolean("passed", e.Passed);
                if (e.Kind == PlaytestTraceRecordKind.Metric) w.WriteNumber("value", Math.Round(e.Value, 6));
                if (!string.IsNullOrEmpty(e.Detail)) w.WriteString("detail", e.Detail);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    public void Save(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Trace output path is required.", nameof(path));
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{path}.tmp.{Environment.ProcessId}";
        File.WriteAllText(tmp, ToJson(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }

    public static PlaytestTraceReport Load(string path) => FromJson(File.ReadAllText(path));

    public static PlaytestTraceReport FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("Playtest trace JSON is empty.");
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        string schema = root.GetProperty("schema").GetString() ?? string.Empty;
        if (!string.Equals(schema, SchemaId, StringComparison.Ordinal))
            throw new InvalidDataException($"Unsupported playtest trace schema '{schema}'.");

        string appName = root.GetProperty("applicationName").GetString() ?? string.Empty;
        string sceneStr = root.GetProperty("sceneGuid").GetString() ?? string.Empty;
        AssetGuid sceneGuid = AssetGuid.TryParse(sceneStr, out AssetGuid parsedScene) ? parsedScene : default;
        ulong fixedTicks = root.GetProperty("fixedTicks").GetUInt64();
        int exitCode = root.GetProperty("exitCode").GetInt32();
        bool allPassed = root.GetProperty("allAssertionsPassed").GetBoolean();
        int failedCount = root.GetProperty("failedAssertionCount").GetInt32();
        int eventsCount = root.GetProperty("eventsCount").GetInt32();
        int assertionsCount = root.GetProperty("assertionsCount").GetInt32();
        int metricsCount = root.GetProperty("metricsCount").GetInt32();

        var entries = new List<PlaytestTraceEntry>();
        foreach (JsonElement el in root.GetProperty("entries").EnumerateArray())
        {
            ulong tick = el.GetProperty("tick").GetUInt64();
            double elapsed = el.GetProperty("elapsedSeconds").GetDouble();
            string kindStr = el.GetProperty("kind").GetString() ?? string.Empty;
            PlaytestTraceRecordKind kind = kindStr switch
            {
                "Event" => PlaytestTraceRecordKind.Event,
                "Assertion" => PlaytestTraceRecordKind.Assertion,
                "Metric" => PlaytestTraceRecordKind.Metric,
                _ => throw new InvalidDataException($"Unknown playtest trace entry kind '{kindStr}'."),
            };
            string name = el.GetProperty("name").GetString() ?? string.Empty;
            bool passed = el.TryGetProperty("passed", out JsonElement pEl) ? pEl.GetBoolean() : true;
            double value = el.TryGetProperty("value", out JsonElement vEl) ? vEl.GetDouble() : 0.0;
            string detail = el.TryGetProperty("detail", out JsonElement dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;
            entries.Add(new PlaytestTraceEntry(tick, elapsed, kind, name, passed, detail, value));
        }

        return new PlaytestTraceReport(
            schema, appName, sceneGuid, fixedTicks, exitCode, allPassed, failedCount, eventsCount, assertionsCount, metricsCount, entries);
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Tidefront.GameLogic;

public enum SemanticPhase : byte
{
    FixedStart = 0,
    Spawn = 1,
    Combat = 2,
    Movement = 3,
    TickEnd = 4,
}

public readonly record struct SemanticTraceEntry(
    ulong Tick,
    SemanticPhase Phase,
    uint SeqInPhase,
    string LogicalEntityId,
    string EventKind,
    string CanonicalPayload);

public readonly record struct TickObservation(
    ulong Tick,
    int ActiveThreatCount,
    int ActiveHostileProjectiles,
    int ViewportProjectedCount,
    string ProtectedStateDigest,
    int Score,
    string ActiveSpawnIdsCsv);

public readonly record struct WindowTimingStats(
    int SampleCount,
    int ValidGpuSampleCount,
    double CpuP50Ms,
    double CpuP95Ms,
    double? GpuP50Ms,
    double? GpuP95Ms,
    int GcGen0 = 0,
    int GcGen1 = 0,
    int GcGen2 = 0);

public sealed record TidefrontWindowTimingReport(
    WindowTimingStats Whole,
    WindowTimingStats WindowW,
    WindowTimingStats Tail,
    uint ViewportWidth = 0,
    uint ViewportHeight = 0,
    string PresentMode = "",
    int SkippedUnchangedFrames = 0,
    bool GpuFrameAttributionExact = false);

// Host-neutral deterministic semantic trace excluding wall-clock durations, pointers, and host logs.
public sealed class TidefrontSemanticTrace
{
    public const string SchemaId = "tidefront.semantic_trace/1";

    private readonly List<SemanticTraceEntry> _entries = new(256);
    private readonly List<TickObservation> _ticks = new(4600);
    private readonly uint[] _phaseSeq = new uint[5];

    public IReadOnlyList<SemanticTraceEntry> Entries => _entries;
    public IReadOnlyList<TickObservation> TickObservations => _ticks;

    public void Reset()
    {
        _entries.Clear();
        _ticks.Clear();
        Array.Clear(_phaseSeq);
    }

    public void BeginTick() => Array.Clear(_phaseSeq);

    public void Record(ulong tick, SemanticPhase phase, string logicalEntityId, string eventKind, string canonicalPayload)
    {
        uint seq = _phaseSeq[(int)phase]++;
        _entries.Add(new SemanticTraceEntry(tick, phase, seq, logicalEntityId, eventKind, canonicalPayload));
    }

    public void RecordTickObservation(in TickObservation obs) => _ticks.Add(obs);

    public string ComputeCanonicalDigest() =>
        TidefrontWaveSchedule.ComputeSha256Hex(Encoding.UTF8.GetBytes(ToJsonLines()));

    public string ToJsonLines()
    {
        var sb = new StringBuilder(_entries.Count * 96 + _ticks.Count * 80);
        sb.Append("{\"schema\":\"").Append(SchemaId)
          .Append("\",\"entryCount\":").Append(_entries.Count.ToString(CultureInfo.InvariantCulture))
          .Append(",\"tickCount\":").Append(_ticks.Count.ToString(CultureInfo.InvariantCulture))
          .Append("}\n");
        foreach (SemanticTraceEntry e in _entries)
        {
            sb.Append("{\"k\":\"e\",\"t\":").Append(e.Tick.ToString(CultureInfo.InvariantCulture))
              .Append(",\"p\":").Append(((int)e.Phase).ToString(CultureInfo.InvariantCulture))
              .Append(",\"s\":").Append(e.SeqInPhase.ToString(CultureInfo.InvariantCulture))
              .Append(",\"id\":").Append(JsonSerializer.Serialize(e.LogicalEntityId))
              .Append(",\"ev\":").Append(JsonSerializer.Serialize(e.EventKind))
              .Append(",\"pl\":").Append(JsonSerializer.Serialize(e.CanonicalPayload))
              .Append("}\n");
        }
        foreach (TickObservation o in _ticks)
        {
            sb.Append("{\"k\":\"o\",\"t\":").Append(o.Tick.ToString(CultureInfo.InvariantCulture))
              .Append(",\"at\":").Append(o.ActiveThreatCount.ToString(CultureInfo.InvariantCulture))
              .Append(",\"hp\":").Append(o.ActiveHostileProjectiles.ToString(CultureInfo.InvariantCulture))
              .Append(",\"vp\":").Append(o.ViewportProjectedCount.ToString(CultureInfo.InvariantCulture))
              .Append(",\"pd\":\"").Append(o.ProtectedStateDigest)
              .Append("\",\"sc\":").Append(o.Score.ToString(CultureInfo.InvariantCulture))
              .Append(",\"ids\":").Append(JsonSerializer.Serialize(o.ActiveSpawnIdsCsv))
              .Append("}\n");
        }
        return sb.ToString();
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, ToJsonLines(), new UTF8Encoding(false));
    }

    public static TidefrontSemanticTrace Load(string path) => Parse(File.ReadAllText(path, Encoding.UTF8));

    // Strictly validates header schema, record kinds, tick ordering, and declared counts.
    public static TidefrontSemanticTrace Parse(string jsonLines)
    {
        var trace = new TidefrontSemanticTrace();
        using var sr = new StringReader(jsonLines);
        string? header = sr.ReadLine();
        if (string.IsNullOrWhiteSpace(header)) throw new InvalidDataException("Empty semantic trace.");
        int expectedEntries, expectedTicks;
        using (JsonDocument hDoc = JsonDocument.Parse(header))
        {
            JsonElement hr = hDoc.RootElement;
            if (!hr.TryGetProperty("schema", out JsonElement sc) || sc.GetString() != SchemaId)
                throw new InvalidDataException($"Unsupported semantic trace schema '{(hr.TryGetProperty("schema", out JsonElement s2) ? s2.GetString() : "<missing>")}'.");
            expectedEntries = hr.GetProperty("entryCount").GetInt32();
            expectedTicks = hr.GetProperty("tickCount").GetInt32();
        }

        ulong? lastObsTick = null;
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement r = doc.RootElement;
            string k = r.GetProperty("k").GetString()!;
            if (k == "e")
            {
                int phaseInt = r.GetProperty("p").GetInt32();
                if (phaseInt < 0 || phaseInt > (int)SemanticPhase.TickEnd)
                    throw new InvalidDataException($"Invalid semantic phase {phaseInt}.");
                trace._entries.Add(new SemanticTraceEntry(
                    r.GetProperty("t").GetUInt64(),
                    (SemanticPhase)phaseInt,
                    r.GetProperty("s").GetUInt32(),
                    r.GetProperty("id").GetString()!,
                    r.GetProperty("ev").GetString()!,
                    r.GetProperty("pl").GetString()!));
            }
            else if (k == "o")
            {
                ulong tick = r.GetProperty("t").GetUInt64();
                if (lastObsTick.HasValue && tick <= lastObsTick.Value)
                    throw new InvalidDataException($"Non-strictly-increasing tick observation {tick} after {lastObsTick.Value}.");
                lastObsTick = tick;
                trace._ticks.Add(new TickObservation(
                    tick,
                    r.GetProperty("at").GetInt32(),
                    r.GetProperty("hp").GetInt32(),
                    r.GetProperty("vp").GetInt32(),
                    r.GetProperty("pd").GetString()!,
                    r.GetProperty("sc").GetInt32(),
                    r.GetProperty("ids").GetString()!));
            }
            else
            {
                throw new InvalidDataException($"Unknown semantic trace record kind '{k}'.");
            }
        }
        if (trace._entries.Count != expectedEntries || trace._ticks.Count != expectedTicks)
            throw new InvalidDataException($"Semantic trace count mismatch: entries {trace._entries.Count}/{expectedEntries}, ticks {trace._ticks.Count}/{expectedTicks}.");
        return trace;
    }
}

// Collects per-window CPU, GPU, and GC samples during capture-free Tier B2 timing runs.
public sealed class WindowTimingAccumulator
{
    private readonly List<double> _wholeCpu = new(512), _wholeGpu = new(512);
    private readonly List<double> _winCpu = new(256), _winGpu = new(256);
    private readonly List<double> _tailCpu = new(128), _tailGpu = new(128);
    private uint _viewportW, _viewportH;
    private string _presentMode = string.Empty;
    private int _skippedUnchanged;
    private int _startG0, _startG1, _startG2;
    private int _winStartG0, _winStartG1, _winStartG2;
    private int _winEndG0, _winEndG1, _winEndG2;
    private bool _startedGc, _enteredWinGc, _enteredTailGc;

    public void Record(ulong simTick, ulong windowStart, ulong windowEnd, double cpuMs, float? gpuMs)
    {
        if (!double.IsFinite(cpuMs) || cpuMs < 0.0) return;
        float? cleanGpu = gpuMs.HasValue && float.IsFinite(gpuMs.Value) && gpuMs.Value >= 0.0f ? gpuMs : null;
        CaptureGcBoundaries(simTick, windowStart, windowEnd);

        _wholeCpu.Add(cpuMs);
        if (cleanGpu.HasValue) _wholeGpu.Add(cleanGpu.Value);
        if (simTick >= windowStart && simTick < windowEnd)
        {
            _winCpu.Add(cpuMs);
            if (cleanGpu.HasValue) _winGpu.Add(cleanGpu.Value);
        }
        else if (simTick >= windowEnd)
        {
            _tailCpu.Add(cpuMs);
            if (cleanGpu.HasValue) _tailGpu.Add(cleanGpu.Value);
        }
    }

    public void SetMetadata(uint viewportWidth, uint viewportHeight, string presentMode)
    {
        _viewportW = viewportWidth;
        _viewportH = viewportHeight;
        _presentMode = presentMode;
    }

    public void RecordSkippedUnchanged() => _skippedUnchanged++;

    public TidefrontWindowTimingReport Build()
    {
        int endG0 = GC.CollectionCount(0), endG1 = GC.CollectionCount(1), endG2 = GC.CollectionCount(2);
        int wG0 = _startedGc ? Math.Max(0, endG0 - _startG0) : 0;
        int wG1 = _startedGc ? Math.Max(0, endG1 - _startG1) : 0;
        int wG2 = _startedGc ? Math.Max(0, endG2 - _startG2) : 0;
        int winEnd0 = _enteredTailGc ? _winEndG0 : endG0;
        int winEnd1 = _enteredTailGc ? _winEndG1 : endG1;
        int winEnd2 = _enteredTailGc ? _winEndG2 : endG2;
        int winG0 = _enteredWinGc ? Math.Max(0, winEnd0 - _winStartG0) : 0;
        int winG1 = _enteredWinGc ? Math.Max(0, winEnd1 - _winStartG1) : 0;
        int winG2 = _enteredWinGc ? Math.Max(0, winEnd2 - _winStartG2) : 0;
        int tG0 = _enteredTailGc ? Math.Max(0, endG0 - _winEndG0) : 0;
        int tG1 = _enteredTailGc ? Math.Max(0, endG1 - _winEndG1) : 0;
        int tG2 = _enteredTailGc ? Math.Max(0, endG2 - _winEndG2) : 0;

        return new TidefrontWindowTimingReport(
            Summarize(_wholeCpu, _wholeGpu, wG0, wG1, wG2),
            Summarize(_winCpu, _winGpu, winG0, winG1, winG2),
            Summarize(_tailCpu, _tailGpu, tG0, tG1, tG2),
            _viewportW, _viewportH, _presentMode, _skippedUnchanged, GpuFrameAttributionExact: false);
    }

    private void CaptureGcBoundaries(ulong simTick, ulong windowStart, ulong windowEnd)
    {
        if (!_startedGc)
        {
            _startedGc = true;
            _startG0 = GC.CollectionCount(0);
            _startG1 = GC.CollectionCount(1);
            _startG2 = GC.CollectionCount(2);
        }
        if (!_enteredWinGc && simTick >= windowStart)
        {
            _enteredWinGc = true;
            _winStartG0 = GC.CollectionCount(0);
            _winStartG1 = GC.CollectionCount(1);
            _winStartG2 = GC.CollectionCount(2);
        }
        if (!_enteredTailGc && simTick >= windowEnd)
        {
            _enteredTailGc = true;
            _winEndG0 = GC.CollectionCount(0);
            _winEndG1 = GC.CollectionCount(1);
            _winEndG2 = GC.CollectionCount(2);
        }
    }

    private static WindowTimingStats Summarize(List<double> cpu, List<double> gpu, int g0, int g1, int g2)
    {
        double c50 = Percentile(cpu, 0.50);
        double c95 = Percentile(cpu, 0.95);
        double? g50 = gpu.Count > 0 ? Percentile(gpu, 0.50) : null;
        double? g95 = gpu.Count > 0 ? Percentile(gpu, 0.95) : null;
        return new WindowTimingStats(cpu.Count, gpu.Count, c50, c95, g50, g95, g0, g1, g2);
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0.0;
        double[] copy = values.ToArray();
        Array.Sort(copy);
        int idx = Math.Clamp((int)Math.Ceiling(p * copy.Length) - 1, 0, copy.Length - 1);
        return copy[idx];
    }
}

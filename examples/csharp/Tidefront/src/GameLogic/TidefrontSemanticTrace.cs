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
    double? GpuP95Ms);

public sealed record TidefrontWindowTimingReport(
    WindowTimingStats Whole,
    WindowTimingStats WindowW,
    WindowTimingStats Tail);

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

    public static TidefrontSemanticTrace Parse(string jsonLines)
    {
        var trace = new TidefrontSemanticTrace();
        using var sr = new StringReader(jsonLines);
        string? header = sr.ReadLine();
        if (string.IsNullOrWhiteSpace(header)) throw new InvalidDataException("Empty semantic trace.");
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement r = doc.RootElement;
            string k = r.GetProperty("k").GetString()!;
            if (k == "e")
            {
                trace._entries.Add(new SemanticTraceEntry(
                    r.GetProperty("t").GetUInt64(),
                    (SemanticPhase)r.GetProperty("p").GetInt32(),
                    r.GetProperty("s").GetUInt32(),
                    r.GetProperty("id").GetString()!,
                    r.GetProperty("ev").GetString()!,
                    r.GetProperty("pl").GetString()!));
            }
            else if (k == "o")
            {
                trace._ticks.Add(new TickObservation(
                    r.GetProperty("t").GetUInt64(),
                    r.GetProperty("at").GetInt32(),
                    r.GetProperty("hp").GetInt32(),
                    r.GetProperty("vp").GetInt32(),
                    r.GetProperty("pd").GetString()!,
                    r.GetProperty("sc").GetInt32(),
                    r.GetProperty("ids").GetString()!));
            }
        }
        return trace;
    }
}

// Collects per-window CPU and GPU frame samples during capture-free Tier B2 timing runs.
public sealed class WindowTimingAccumulator
{
    private readonly List<double> _wholeCpu = new(512), _wholeGpu = new(512);
    private readonly List<double> _winCpu = new(256), _winGpu = new(256);
    private readonly List<double> _tailCpu = new(128), _tailGpu = new(128);

    public void Record(ulong simTick, ulong windowStart, ulong windowEnd, double cpuMs, float? gpuMs)
    {
        _wholeCpu.Add(cpuMs);
        if (gpuMs.HasValue) _wholeGpu.Add(gpuMs.Value);
        if (simTick >= windowStart && simTick < windowEnd)
        {
            _winCpu.Add(cpuMs);
            if (gpuMs.HasValue) _winGpu.Add(gpuMs.Value);
        }
        else if (simTick >= windowEnd)
        {
            _tailCpu.Add(cpuMs);
            if (gpuMs.HasValue) _tailGpu.Add(gpuMs.Value);
        }
    }

    public TidefrontWindowTimingReport Build() => new(Summarize(_wholeCpu, _wholeGpu), Summarize(_winCpu, _winGpu), Summarize(_tailCpu, _tailGpu));

    private static WindowTimingStats Summarize(List<double> cpu, List<double> gpu)
    {
        double c50 = Percentile(cpu, 0.50);
        double c95 = Percentile(cpu, 0.95);
        double? g50 = gpu.Count > 0 ? Percentile(gpu, 0.50) : null;
        double? g95 = gpu.Count > 0 ? Percentile(gpu, 0.95) : null;
        return new WindowTimingStats(cpu.Count, gpu.Count, c50, c95, g50, g95);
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

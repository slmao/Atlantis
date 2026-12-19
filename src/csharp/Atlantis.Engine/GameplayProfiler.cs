using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Atlantis.Engine;

public readonly record struct GameplaySlowFrame(
    ulong Tick,
    string PhaseGroup,
    double TotalMs,
    string TopSystemName,
    double TopSystemMs,
    long TopSystemAllocatedBytes);

public sealed record GameplaySystemProfile(
    string Name,
    SystemPhase Phase,
    int Order,
    int ExecutionIndex,
    ulong Invocations,
    double TotalMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs,
    double PercentOfTotal,
    long TotalAllocatedBytes,
    long MaxAllocatedBytes,
    int GcGen0Triggers,
    int GcGen1Triggers,
    int GcGen2Triggers);

// Immutable per-system profiling report serialized as atlantis.gameplay_profile/1 (Spec 0231 R2).
public sealed record GameplayProfileReport(
    string Schema,
    ulong FixedTicks,
    ulong UpdatePasses,
    double SlowFrameThresholdMs,
    double TotalMeasuredMs,
    long TotalAllocatedBytes,
    IReadOnlyList<GameplaySystemProfile> Systems,
    IReadOnlyList<GameplaySlowFrame> SlowFrames)
{
    public const string SchemaId = "atlantis.gameplay_profile/1";

    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("schema", Schema);
            w.WriteNumber("fixedTicks", FixedTicks);
            w.WriteNumber("updatePasses", UpdatePasses);
            w.WriteNumber("slowFrameThresholdMs", Math.Round(SlowFrameThresholdMs, 4));
            w.WriteNumber("totalMeasuredMs", Math.Round(TotalMeasuredMs, 4));
            w.WriteNumber("totalAllocatedBytes", TotalAllocatedBytes);
            w.WriteStartArray("systems");
            for (int i = 0; i < Systems.Count; ++i)
            {
                GameplaySystemProfile s = Systems[i];
                w.WriteStartObject();
                w.WriteString("name", s.Name);
                w.WriteString("phase", s.Phase.ToString());
                w.WriteNumber("order", s.Order);
                w.WriteNumber("executionIndex", s.ExecutionIndex);
                w.WriteNumber("invocations", s.Invocations);
                w.WriteNumber("totalMs", Math.Round(s.TotalMs, 4));
                w.WriteNumber("p50Ms", Math.Round(s.P50Ms, 4));
                w.WriteNumber("p95Ms", Math.Round(s.P95Ms, 4));
                w.WriteNumber("p99Ms", Math.Round(s.P99Ms, 4));
                w.WriteNumber("maxMs", Math.Round(s.MaxMs, 4));
                w.WriteNumber("percentOfTotal", Math.Round(s.PercentOfTotal, 2));
                w.WriteNumber("totalAllocatedBytes", s.TotalAllocatedBytes);
                w.WriteNumber("maxAllocatedBytes", s.MaxAllocatedBytes);
                w.WriteNumber("gcGen0Triggers", s.GcGen0Triggers);
                w.WriteNumber("gcGen1Triggers", s.GcGen1Triggers);
                w.WriteNumber("gcGen2Triggers", s.GcGen2Triggers);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("slowFrames");
            for (int i = 0; i < SlowFrames.Count; ++i)
            {
                GameplaySlowFrame sf = SlowFrames[i];
                w.WriteStartObject();
                w.WriteNumber("tick", sf.Tick);
                w.WriteString("phaseGroup", sf.PhaseGroup);
                w.WriteNumber("totalMs", Math.Round(sf.TotalMs, 4));
                w.WriteString("topSystemName", sf.TopSystemName);
                w.WriteNumber("topSystemMs", Math.Round(sf.TopSystemMs, 4));
                w.WriteNumber("topSystemAllocatedBytes", sf.TopSystemAllocatedBytes);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    public void Save(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Profile output path is required.", nameof(path));
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{path}.tmp.{Environment.ProcessId}";
        File.WriteAllText(tmp, ToJson(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }

    public string FormatSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### Gameplay Profile ({FixedTicks} fixed ticks, {UpdatePasses} updates, total={TotalMeasuredMs.ToString("F3", CultureInfo.InvariantCulture)} ms, alloc={TotalAllocatedBytes} B)");
        sb.AppendLine("| System | Phase | Calls | Total (ms) | % | P50 | P95 | Max | Alloc (B) | GC (0/1/2) |");
        sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");
        for (int i = 0; i < Systems.Count; ++i)
        {
            GameplaySystemProfile s = Systems[i];
            sb.Append("| `").Append(s.Name).Append("` | ").Append(s.Phase).Append(" | ").Append(s.Invocations)
              .Append(" | ").Append(s.TotalMs.ToString("F3", CultureInfo.InvariantCulture))
              .Append(" | ").Append(s.PercentOfTotal.ToString("F1", CultureInfo.InvariantCulture)).Append('%')
              .Append(" | ").Append(s.P50Ms.ToString("F3", CultureInfo.InvariantCulture))
              .Append(" | ").Append(s.P95Ms.ToString("F3", CultureInfo.InvariantCulture))
              .Append(" | ").Append(s.MaxMs.ToString("F3", CultureInfo.InvariantCulture))
              .Append(" | ").Append(s.TotalAllocatedBytes)
              .Append(" | ").Append(s.GcGen0Triggers).Append('/').Append(s.GcGen1Triggers).Append('/').Append(s.GcGen2Triggers)
              .AppendLine(" |");
        }
        if (SlowFrames.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Slow passes (> {SlowFrameThresholdMs.ToString("F2", CultureInfo.InvariantCulture)} ms): {SlowFrames.Count}");
            for (int i = 0; i < SlowFrames.Count; ++i)
            {
                GameplaySlowFrame sf = SlowFrames[i];
                sb.Append("- tick ").Append(sf.Tick).Append(" [").Append(sf.PhaseGroup).Append("]: ")
                  .Append(sf.TotalMs.ToString("F3", CultureInfo.InvariantCulture)).Append(" ms — top `")
                  .Append(sf.TopSystemName).Append("` (").Append(sf.TopSystemMs.ToString("F3", CultureInfo.InvariantCulture))
                  .Append(" ms, ").Append(sf.TopSystemAllocatedBytes).AppendLine(" B)");
            }
        }
        return sb.ToString();
    }
}

// Opt-in zero-allocation per-system profiler hooked into SystemScheduler (Spec 0231 R2).
public sealed class GameplayProfiler
{
    internal const string FixedPassName = "FixedTick";
    internal const string UpdatePassName = "RenderUpdate";

    private readonly GameplaySlowFrame[] _slowRing;
    private SystemExecutionPlan? _boundPlan;
    private SystemBucket[] _buckets = Array.Empty<SystemBucket>();
    private ulong _fixedTicks;
    private ulong _updatePasses;
    private int _slowWriteIndex;
    private int _slowCount;

    private ulong _passTick;
    private string _passGroup = FixedPassName;
    private bool _passIsFixed;
    private double _passTotalMs;
    private int _passTopIndex;
    private double _passTopMs;
    private long _passTopAlloc;

    public GameplayProfiler(double slowFrameThresholdMs = 16.67, int maxSlowFrames = 16)
    {
        if (!double.IsFinite(slowFrameThresholdMs) || slowFrameThresholdMs < 0.0)
            throw new ArgumentOutOfRangeException(nameof(slowFrameThresholdMs));
        if (maxSlowFrames < 0)
            throw new ArgumentOutOfRangeException(nameof(maxSlowFrames));
        SlowFrameThresholdMs = slowFrameThresholdMs;
        _slowRing = maxSlowFrames > 0 ? new GameplaySlowFrame[maxSlowFrames] : Array.Empty<GameplaySlowFrame>();
    }

    public double SlowFrameThresholdMs { get; }
    public ulong FixedTicks => _fixedTicks;
    public ulong UpdatePasses => _updatePasses;

    public void Reset()
    {
        _fixedTicks = 0;
        _updatePasses = 0;
        _slowWriteIndex = 0;
        _slowCount = 0;
        for (int i = 0; i < _buckets.Length; ++i) _buckets[i].Reset();
    }

    internal void EnsureBound(SystemExecutionPlan plan)
    {
        if (ReferenceEquals(_boundPlan, plan)) return;
        _boundPlan = plan;
        int n = plan.Entries.Count;
        _buckets = new SystemBucket[n];
        for (int i = 0; i < n; ++i) _buckets[i] = new SystemBucket(plan.Entries[i]);
        Reset();
    }

    internal void BeginPass(ulong tick, bool isFixed)
    {
        _passTick = tick;
        _passIsFixed = isFixed;
        _passGroup = isFixed ? FixedPassName : UpdatePassName;
        _passTotalMs = 0.0;
        _passTopIndex = -1;
        _passTopMs = -1.0;
        _passTopAlloc = 0L;
    }

    internal void RecordSystem(int executionIndex, double elapsedMs, long allocDelta, int gc0, int gc1, int gc2)
    {
        if ((uint)executionIndex >= (uint)_buckets.Length) return;
        if (!double.IsFinite(elapsedMs) || elapsedMs < 0.0) elapsedMs = 0.0;
        if (allocDelta < 0L) allocDelta = 0L;

        _buckets[executionIndex].Record(elapsedMs, allocDelta, gc0, gc1, gc2);
        _passTotalMs += elapsedMs;
        if (elapsedMs > _passTopMs)
        {
            _passTopMs = elapsedMs;
            _passTopIndex = executionIndex;
            _passTopAlloc = allocDelta;
        }
    }

    internal void EndPass()
    {
        if (_passIsFixed) _fixedTicks++;
        else _updatePasses++;

        if (_passTotalMs > SlowFrameThresholdMs && _passTopIndex >= 0 && _slowRing.Length > 0)
        {
            _slowRing[_slowWriteIndex] = new GameplaySlowFrame(
                Tick: _passTick,
                PhaseGroup: _passGroup,
                TotalMs: _passTotalMs,
                TopSystemName: _buckets[_passTopIndex].Entry.Name,
                TopSystemMs: _passTopMs,
                TopSystemAllocatedBytes: _passTopAlloc);
            _slowWriteIndex = (_slowWriteIndex + 1) % _slowRing.Length;
            if (_slowCount < _slowRing.Length) _slowCount++;
        }
    }

    public GameplayProfileReport BuildReport()
    {
        double totalMs = 0.0;
        long totalAlloc = 0L;
        for (int i = 0; i < _buckets.Length; ++i)
        {
            totalMs += _buckets[i].TotalMs;
            totalAlloc += _buckets[i].TotalAllocatedBytes;
        }

        var systems = new List<GameplaySystemProfile>(_buckets.Length);
        for (int i = 0; i < _buckets.Length; ++i)
        {
            SystemBucket b = _buckets[i];
            double pct = totalMs > 0.0 ? (b.TotalMs * 100.0 / totalMs) : 0.0;
            systems.Add(new GameplaySystemProfile(
                Name: b.Entry.Name,
                Phase: b.Entry.Phase,
                Order: b.Entry.Order,
                ExecutionIndex: b.Entry.ExecutionIndex,
                Invocations: b.Invocations,
                TotalMs: b.TotalMs,
                P50Ms: b.Histogram.Percentile(0.50),
                P95Ms: b.Histogram.Percentile(0.95),
                P99Ms: b.Histogram.Percentile(0.99),
                MaxMs: b.MaxMs,
                PercentOfTotal: pct,
                TotalAllocatedBytes: b.TotalAllocatedBytes,
                MaxAllocatedBytes: b.MaxAllocatedBytes,
                GcGen0Triggers: b.GcGen0,
                GcGen1Triggers: b.GcGen1,
                GcGen2Triggers: b.GcGen2));
        }
        systems.Sort(static (a, b) =>
        {
            int c = b.TotalMs.CompareTo(a.TotalMs);
            return c != 0 ? c : a.ExecutionIndex.CompareTo(b.ExecutionIndex);
        });

        var slowFrames = new List<GameplaySlowFrame>(_slowCount);
        if (_slowCount > 0)
        {
            int start = _slowCount == _slowRing.Length ? _slowWriteIndex : 0;
            for (int i = 0; i < _slowCount; ++i)
                slowFrames.Add(_slowRing[(start + i) % _slowRing.Length]);
        }

        return new GameplayProfileReport(
            Schema: GameplayProfileReport.SchemaId,
            FixedTicks: _fixedTicks,
            UpdatePasses: _updatePasses,
            SlowFrameThresholdMs: SlowFrameThresholdMs,
            TotalMeasuredMs: totalMs,
            TotalAllocatedBytes: totalAlloc,
            Systems: systems,
            SlowFrames: slowFrames);
    }

    private sealed class SystemBucket
    {
        public readonly SystemScheduleEntry Entry;
        public FrameTimeHistogram Histogram = new();
        public ulong Invocations;
        public double TotalMs;
        public double MaxMs;
        public long TotalAllocatedBytes;
        public long MaxAllocatedBytes;
        public int GcGen0;
        public int GcGen1;
        public int GcGen2;

        public SystemBucket(SystemScheduleEntry entry) => Entry = entry;

        public void Record(double elapsedMs, long allocDelta, int gc0, int gc1, int gc2)
        {
            Invocations++;
            TotalMs += elapsedMs;
            if (elapsedMs > MaxMs) MaxMs = elapsedMs;
            Histogram.Record(elapsedMs);
            TotalAllocatedBytes += allocDelta;
            if (allocDelta > MaxAllocatedBytes) MaxAllocatedBytes = allocDelta;
            GcGen0 += gc0;
            GcGen1 += gc1;
            GcGen2 += gc2;
        }

        public void Reset()
        {
            Histogram = new FrameTimeHistogram();
            Invocations = 0;
            TotalMs = 0.0;
            MaxMs = 0.0;
            TotalAllocatedBytes = 0L;
            MaxAllocatedBytes = 0L;
            GcGen0 = 0;
            GcGen1 = 0;
            GcGen2 = 0;
        }
    }
}

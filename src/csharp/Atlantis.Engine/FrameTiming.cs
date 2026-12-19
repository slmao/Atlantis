using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Atlantis.Engine;

// Three-way frame timing attribution plus additive startup, tail-latency, and peak-memory metrics (Specs 0207/0216).
public readonly record struct FrameTimingSummary(
    ulong Frames,
    ulong FixedTicks,
    double ManagedTickMs,
    double ManagedUpdateMs,
    double BoundaryMs,
    long BoundaryCrossings,
    double NativeFrameMs,
    long TotalAllocatedBytes)
{
    public const string SchemaId = "atlantis.game_timing/1";

    public double StartupMs { get; init; }
    public double FrameP50Ms { get; init; }
    public double FrameP95Ms { get; init; }
    public double FrameP99Ms { get; init; }
    public double FrameMaxMs { get; init; }
    public long PeakWorkingSetBytes { get; init; }
    public int GcGen0 { get; init; }
    public int GcGen1 { get; init; }
    public int GcGen2 { get; init; }

    public string ToJson()
    {
        static string F(double v) => v.ToString("F4", CultureInfo.InvariantCulture);
        return $"{{\"schema\":\"{SchemaId}\",\"frames\":{Frames},\"fixedTicks\":{FixedTicks}," +
               $"\"managedTickMs\":{F(ManagedTickMs)},\"managedUpdateMs\":{F(ManagedUpdateMs)}," +
               $"\"boundaryMs\":{F(BoundaryMs)},\"boundaryCrossings\":{BoundaryCrossings}," +
               $"\"nativeFrameMs\":{F(NativeFrameMs)},\"totalAllocatedBytes\":{TotalAllocatedBytes}," +
               $"\"startupMs\":{F(StartupMs)},\"frameP50Ms\":{F(FrameP50Ms)}," +
               $"\"frameP95Ms\":{F(FrameP95Ms)},\"frameP99Ms\":{F(FrameP99Ms)}," +
               $"\"frameMaxMs\":{F(FrameMaxMs)},\"peakWorkingSetBytes\":{PeakWorkingSetBytes}," +
               $"\"gcGen0Collections\":{GcGen0},\"gcGen1Collections\":{GcGen1},\"gcGen2Collections\":{GcGen2}}}\n";
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{path}.tmp.{Environment.ProcessId}";
        File.WriteAllText(tmp, ToJson(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }
}

// Preallocated 0.05 ms fixed-bucket frame-time histogram (0..250 ms + overflow) with zero per-frame allocations (Spec 0216 R3).
internal sealed class FrameTimeHistogram
{
    private const double BucketWidthMs = 0.05;
    private const double BucketsPerMs = 20.0;
    private const int RegularBuckets = 5000;

    private readonly uint[] _buckets = new uint[RegularBuckets + 1];
    private ulong _count;
    private double _maxMs;

    public ulong Count => _count;
    public double MaxMs => _maxMs;

    public void Record(double frameMs)
    {
        if (!double.IsFinite(frameMs) || frameMs < 0.0) frameMs = 0.0;
        if (frameMs > _maxMs) _maxMs = frameMs;
        double scaled = frameMs * BucketsPerMs;
        int index = scaled >= RegularBuckets ? RegularBuckets : (int)scaled;
        _buckets[index]++;
        _count++;
    }

    public double Percentile(double quantile)
    {
        if (_count == 0) return 0.0;
        ulong target = Math.Clamp((ulong)Math.Ceiling(quantile * _count), 1ul, _count);
        ulong cumulative = 0;
        for (int i = 0; i < RegularBuckets; ++i)
        {
            cumulative += _buckets[i];
            if (cumulative >= target) return Math.Min(_maxMs, (i + 1) * BucketWidthMs);
        }
        return _maxMs;
    }
}

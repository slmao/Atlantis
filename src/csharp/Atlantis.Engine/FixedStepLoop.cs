using System;

namespace Atlantis.Engine;

// Pure-managed deterministic fixed-timestep accumulator (Spec 0205 R3).
public sealed class FixedStepLoop
{
    private double _accumulator;

    public FixedStepLoop(float fixedDeltaTime = 1.0f / 60.0f, double maxFrameDelta = 0.25, int maxFixedStepsPerFrame = 4)
    {
        if (!float.IsFinite(fixedDeltaTime) || fixedDeltaTime <= 0.0f)
            throw new ArgumentOutOfRangeException(nameof(fixedDeltaTime), "fixedDeltaTime must be finite and > 0.");
        if (!double.IsFinite(maxFrameDelta) || maxFrameDelta <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(maxFrameDelta), "maxFrameDelta must be finite and > 0.");
        if (maxFixedStepsPerFrame < 1)
            throw new ArgumentOutOfRangeException(nameof(maxFixedStepsPerFrame), "maxFixedStepsPerFrame must be >= 1.");

        FixedDeltaTime = fixedDeltaTime;
        MaxFrameDelta = maxFrameDelta;
        MaxFixedStepsPerFrame = maxFixedStepsPerFrame;
    }

    public float FixedDeltaTime { get; }
    public double MaxFrameDelta { get; }
    public int MaxFixedStepsPerFrame { get; }
    public ulong TickCount { get; private set; }
    public double ElapsedFixedTime => TickCount * (double)FixedDeltaTime;
    public double Accumulator => _accumulator;

    // Clamps wall delta and returns how many fixed ticks [0..MaxFixedStepsPerFrame] to run this frame.
    public int Advance(double wallDeltaSeconds)
    {
        if (!double.IsFinite(wallDeltaSeconds) || wallDeltaSeconds <= 0.0) return 0;
        double clamped = Math.Min(wallDeltaSeconds, MaxFrameDelta);
        _accumulator += clamped;

        int steps = 0;
        double step = FixedDeltaTime;
        while (_accumulator + 1e-9 >= step && steps < MaxFixedStepsPerFrame)
        {
            _accumulator = Math.Max(0.0, _accumulator - step);
            steps++;
        }
        if (steps == MaxFixedStepsPerFrame && _accumulator > step)
        {
            // Drop excess lag after capping to prevent spiral-of-death accumulation.
            _accumulator = 0.0;
        }
        return steps;
    }

    public void RecordCompletedTick() => TickCount++;
    internal void ResetAccumulator() => _accumulator = 0.0;
}

using System;

namespace Atlantis.Engine;

// Backend-agnostic swapchain presentation policy mirroring AtlantisPresentMode (Spec 0243 R1/R4).
public enum PresentMode : uint
{
    Fifo = 0u,
    Mailbox = 1u,
    Immediate = 2u,
}

// Startup render-path selection mirroring AtlantisRenderPath (Spec 0286 R3 / C ABI v1.18).
public enum RenderPath : uint
{
    Default = 0u,
    Forward = 1u,
    Deferred = 2u,
}

// Startup real-time diffuse GI mode mirroring AtlantisDiffuseGiMode (Specs 0286/0313 / C ABI v1.18/v1.22).
public enum DiffuseGiMode : uint
{
    Legacy = 0u,
    ProbeWorld = 1u,
    ProbeHybrid = 2u,
    ProbeSurfel = 3u,
}

// Startup real-time specular GI mode mirroring AtlantisSpecularGiMode (Spec 0317 / C ABI v1.24).
public enum SpecularGiMode : uint
{
    Off = 0u,
    Hybrid = 1u,
}

// Unified GI quality tier preset mirroring AtlantisGiQualityTier (Spec 0338 / C ABI v1.28).
public enum GiQualityTier : uint
{
    Default = 0u,
    Off = 1u,
    Low = 2u,
    Medium = 3u,
    High = 4u,
}

// Unified GI visual debug view mirroring AtlantisGiDebugView (Spec 0358 / C ABI v1.41).
public enum GiDebugView : uint
{
    Off = 0u,
    DiffuseGiOnly = 1u,
    WorldWeight = 2u,
    SurfelWeight = 3u,
    SurfelGiOnly = 4u,
    CascadeCoverage = 5u,
    FarFieldSkyVis = 6u,
    SurfelBentAo = 7u,
    SpecularGiOnly = 8u,
    SpecularWeight = 9u,
    SpecularHitSource = 10u,
}

[Flags]
public enum GiActiveFlags : uint
{
    None = 0u,
    SurfaceCache = 1u << 0,
    FarCascade = 1u << 1,
    FarField = 1u << 2,
    Surfel = 1u << 3,
    SpecularGi = 1u << 4,
    ForwardProbe = 1u << 5,
}

// Plain-data read-only GI telemetry snapshot mirroring AtlantisGiStatsV1 (Spec 0358 / C ABI v1.41).
public readonly record struct GiStats(
    bool DeferredActive,
    GiQualityTier QualityTier,
    DiffuseGiMode DiffuseMode,
    SpecularGiMode SpecularMode,
    GiDebugView DebugView,
    GiActiveFlags ActiveFlags,
    uint NearRomaResolution,
    ulong DiffuseGiVramBytes,
    ulong SpecularGiVramBytes,
    uint NearSurfaceRecords,
    uint FarSurfaceRecords,
    uint FarFieldDimX,
    uint FarFieldDimZ,
    uint FarFieldSlots,
    uint SurfelCapacity,
    uint AreaLightCount)
{
    public static readonly GiStats Empty = new(
        false, GiQualityTier.Default, DiffuseGiMode.Legacy, SpecularGiMode.Off, GiDebugView.Off,
        GiActiveFlags.None, 0u, 0UL, 0UL, 0u, 0u, 0u, 0u, 0u, 0u, 0u);
}

// Plain-data per-frame main-view render telemetry snapshot (Spec 0243 R2/R4, 0 B steady-state query).
public readonly record struct RenderFrameStats(
    ulong FrameIndex,
    uint ViewportWidth,
    uint ViewportHeight,
    PresentMode ActivePresentMode,
    uint SubmittedDrawItems,
    uint MainPassDraws,
    uint MainPassCulled,
    uint ShadowPassDraws,
    uint ShadowPassCulled,
    uint UiBatchCount,
    uint HudCommandCount,
    uint ActiveDirectionalLights,
    uint ActivePointLights,
    bool GpuTimingSupported,
    bool GpuTimingValid,
    float CpuFrameMs,
    float CpuRecordSubmitMs,
    float PresentWaitMs,
    float? GpuFrameMs)
{
    public static readonly RenderFrameStats Empty = new(
        0UL, 0u, 0u, PresentMode.Fifo, 0u, 0u, 0u, 0u, 0u, 0u, 0u, 0u, 0u,
        false, false, 0.0f, 0.0f, 0.0f, null);
}

// Live render diagnostics, present-mode/GI-tier switching, and in-process PNG frame capture (Specs 0243/0338).
public interface IRenderDiagnostics
{
    RenderFrameStats LastFrameStats { get; }
    PresentMode PreferredPresentMode { get; }
    void SetPresentMode(PresentMode mode);
    bool CaptureFramePng(string outputPath, out uint width, out uint height);
    bool CaptureFramePng(string outputPath) => CaptureFramePng(outputPath, out _, out _);
    GiQualityTier ActiveGiQualityTier => GiQualityTier.Default;
    bool SetGiQualityTier(GiQualityTier tier) => false;
    GiDebugView ActiveGiDebugView => GiDebugView.Off;
    bool SetGiDebugView(GiDebugView view) => false;
    GiStats GiStats => GiStats.Empty;
}

public sealed class EmptyRenderDiagnostics : IRenderDiagnostics
{
    public static readonly EmptyRenderDiagnostics Instance = new();
    private EmptyRenderDiagnostics() { }

    public RenderFrameStats LastFrameStats => RenderFrameStats.Empty;
    public PresentMode PreferredPresentMode => PresentMode.Fifo;
    public void SetPresentMode(PresentMode mode) { }
    public GiQualityTier ActiveGiQualityTier => GiQualityTier.Default;
    public bool SetGiQualityTier(GiQualityTier tier) => false;
    public GiDebugView ActiveGiDebugView => GiDebugView.Off;
    public bool SetGiDebugView(GiDebugView view) => false;
    public GiStats GiStats => GiStats.Empty;
    public bool CaptureFramePng(string outputPath, out uint width, out uint height)
    {
        width = 0u;
        height = 0u;
        return false;
    }
}

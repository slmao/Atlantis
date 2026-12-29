// Spec 0058 R1, Plan 0058 P6: RuntimeControl's value types (Spec 0055) --
// status, step requests and their frame reports, diagnostics. Plain values.
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Linq;

namespace Atlantis.Gameplay;

// Plan 0065 P4 (ADR-0131 D5): SceneGeneration counts the Runtime's scene reloads (0: none).
public sealed record EffectiveSceneEnvironment(bool Enabled, AssetGuid? Asset);

public sealed record RuntimeStatus(bool Paused, ulong Frame, AssetGuid Scene, ulong SceneGeneration = 0)
{
    public bool SupportsRenderLookCapture { get; init; }
    public bool SupportsRenderLookCaptureExtent { get; init; }
    public bool SupportsDirectionalShadowDiagnosticCapture { get; init; }
    public bool SupportsMaterialDiagnosticCapture { get; init; }
    public bool SupportsNormalRoughnessDiagnosticCapture { get; init; }
    public bool SupportsGlassDiagnosticCapture { get; init; }
    public bool SupportsMetallicEnvironmentDiagnosticCapture { get; init; }
    public bool SupportsViewportRectanglePick { get; init; }
    public bool RenderDocAttached { get; init; }
    public bool SupportsGiDebugView { get; init; }
    /// <summary>Settled primary sky mode. Null on hosts without this capability.</summary>
    public bool? SceneBlackSkyBackground { get; init; }
    public EffectiveSceneEnvironment? SceneEnvironment { get; init; }
}

/// <summary>
/// Run <paramref name="Frames"/> frames (at least one); optionally capture the last to a PNG. Plan 0066 P2 (Spec 0066
/// R5): a capture shows no Viewport overlay unless <paramref name="WithOverlay"/>, and then only this client's own.
/// </summary>
public sealed record StepRequest(uint Frames, string? ImagePath = null, bool WithOverlay = false);

public sealed record FrameDirectionalLight(Vector3 Direction, Vector3 Color, float Intensity);

public sealed record FramePointLight(Vector3 Position, Vector3 Color, float Intensity, float Range);

/// <summary>What the renderer drew in a step's last frame. <c>View</c> and <c>Projection</c> hold 16 floats each.</summary>
public sealed record FrameData(
    IReadOnlyList<FrameDirectionalLight> DirectionalLights,
    IReadOnlyList<FramePointLight> PointLights,
    IReadOnlyList<float> View,
    IReadOnlyList<float> Projection,
    ulong DrawItemCount)
{
    /// <summary>Effective camera compensation used for this frame. Null on legacy reports.</summary>
    public float? ExposureCompensationEv { get; init; }
}

public sealed record CapturedImage(string Path, uint Width, uint Height);

public sealed record FrameReport(ulong Frame, bool Applied, FrameData Data, CapturedImage? Image);

/// <summary>Why a step has no report (the wire names).</summary>
public enum ControlError
{
    InvalidRequest,
    NotRendering,
    CaptureFailed,
    Stopped,
    NoGeometry,  // Spec 0064 / ADR-0128: a ray-cast on a Runtime keeping no pick geometry
}

/// <summary>A step's outcome: a report, or why there is none.</summary>
public sealed record StepResult(FrameReport? Report, ControlError? Error)
{
    public bool IsOk => Report is not null;
}

/// <summary>Spec 0192 / ADR-0233 D1: single-frame RenderDoc capture request, report, and error vocabulary.</summary>
public sealed record RenderDocCaptureRequest(string? OutputPathPrefix = null, string? Title = null, bool WithOverlay = false);

public sealed record RenderDocCaptureReport(string Path, ulong Frame, ulong SceneGeneration);

public enum RenderDocCaptureError
{
    Unsupported,
    NotAttached,
    Busy,
    InvalidRequest,
    NotRendering,
    CaptureFailed,
    Stopped,
}

public sealed record RenderDocCaptureResult(RenderDocCaptureReport? Report, RenderDocCaptureError? Error)
{
    public bool IsOk => Report is not null;
}

public enum DiagnosticSeverity
{
    Warning,
    Error,
    Fatal,
}

public sealed record Diagnostic(ulong Sequence, DiagnosticSeverity Severity, string Message);

public sealed record DiagnosticBatch(IReadOnlyList<Diagnostic> Entries, ulong Latest, ulong Dropped);

// Spec 0064 / ADR-0128 D1-D3 (Plan 0064 P3): the camera the Runtime draws
// from, and the ray-cast against what it draws.

/// <summary>
/// A camera to draw from instead of the scene's: <c>WorldMatrix</c> holds the camera's 16-float world matrix,
/// column-major (the scene camera's convention: it looks down its local -Z). Lens values as the World's Camera.
/// </summary>
public sealed record ViewportCamera(IReadOnlyList<float> WorldMatrix, float FovYRadians, float NearZ, float FarZ);

public enum RenderLookCaptureError
{
    Unsupported, Busy, InvalidRequest, StaleProjection, TargetChanged, Unavailable, BudgetExceeded, CaptureFailed, OutcomeUnknown
}

public readonly record struct RenderLookExtent(uint Width, uint Height)
{
    public static RenderLookExtent Default => new(RenderLookCapturedPair.Width, RenderLookCapturedPair.Height);

    public bool IsValid => Width is >= 128 and <= 1920 && Height is >= 128 and <= 1920 &&
        (ulong)Width * Height <= 2_073_600;
}

public sealed record RenderLookCaptureRequest(Authoring.RequireRenderLookDocument Guard, Authoring.ApplyId Apply,
    ulong Generation, ViewportCamera Camera, IReadOnlyList<Authoring.SetProperty> A,
    IReadOnlyList<Authoring.SetProperty> B, string OutputA, string OutputB)
{
    public RenderLookExtent Extent { get; init; } = RenderLookExtent.Default;
}

public sealed record RenderLookCapturedPair(FrameReport A, FrameReport B,
    Authoring.DocumentToken Document, Authoring.ApplyId Apply, ulong Generation, EntityGuid ActiveCamera)
{
    public const uint Width = 960;
    public const uint Height = 540;
}

public sealed record RenderLookCaptureResult(RenderLookCapturedPair? Pair, RenderLookCaptureError? Error);

public sealed record MaterialDiagnosticTarget(EntityGuid Entity, AssetGuid Mesh, AssetGuid Material);

public sealed record MaterialDiagnosticRequest(Authoring.DocumentToken Document, Authoring.ApplyId Apply,
    ulong Generation, ViewportCamera Camera, RenderLookExtent Extent, MaterialDiagnosticTarget Target,
    string NormalPath, string BaseColorPath, ViewportStamp? Viewport = null);

public sealed record MaterialDiagnosticPair(Authoring.DocumentToken Document, Authoring.ApplyId Apply, ulong Generation,
    MaterialDiagnosticTarget Target, AssetGuid Texture, Vector3 Factor, FrameReport Normal, FrameReport BaseColor);

public sealed record MaterialDiagnosticResult(MaterialDiagnosticPair? Pair, RenderLookCaptureError? Error);

public sealed record GlassObservation(Authoring.DocumentToken Document, Authoring.ApplyId Apply,
    ulong Generation, ViewportCamera Camera, RenderLookExtent Extent, uint X, uint Y, ViewportStamp? Viewport = null)
{
    public bool IsValid => Extent.IsValid && X < Extent.Width && Y < Extent.Height &&
        Camera.WorldMatrix.Count == 16 && Camera.WorldMatrix.All(float.IsFinite) &&
        Camera.FovYRadians > 0 && Camera.FovYRadians < MathF.PI && float.IsFinite(Camera.FarZ) &&
        Camera.NearZ > 0 && Camera.FarZ > Camera.NearZ &&
        (Viewport is null || Viewport.Value.SceneGeneration == Generation);

    public bool Matches(GlassObservation other) =>
        Document == other.Document && Apply == other.Apply && Generation == other.Generation &&
        Extent == other.Extent && X == other.X && Y == other.Y && Viewport == other.Viewport &&
        Camera.FovYRadians == other.Camera.FovYRadians && Camera.NearZ == other.Camera.NearZ &&
        Camera.FarZ == other.Camera.FarZ && Camera.WorldMatrix.SequenceEqual(other.Camera.WorldMatrix);
}

public sealed record GlassBindingPick(GlassObservation Observation, MaterialDiagnosticTarget Target, float Distance);
public sealed record GlassBindingPickResult(GlassBindingPick? Value, MaterialBindingPickError? Error);

public sealed record GlassDiagnosticRequest(GlassObservation Observation, MaterialDiagnosticTarget Target,
    string NormalPath, string BlendAlphaPath);
public sealed record GlassDiagnosticPair(GlassObservation Observation, MaterialDiagnosticTarget Target,
    AssetGuid BaseColorTexture, float FactorAlpha, FrameReport Normal, FrameReport BlendAlpha);
public sealed record GlassDiagnosticResult(GlassDiagnosticPair? Pair, RenderLookCaptureError? Error);

public sealed record NormalRoughnessDiagnosticRequest(Authoring.DocumentToken Document, Authoring.ApplyId Apply,
    ulong Generation, ViewportCamera Camera, RenderLookExtent Extent, MaterialDiagnosticTarget Target,
    string ShadedPath, string ShadingNormalPath, string RoughnessPath, ViewportStamp? Viewport = null);

public sealed record NormalRoughnessDiagnosticTriplet(Authoring.DocumentToken Document, Authoring.ApplyId Apply,
    ulong Generation, MaterialDiagnosticTarget Target, AssetGuid? NormalMap, AssetGuid? PackedMap,
    float RoughnessFactor, FrameReport Shaded, FrameReport ShadingNormal, FrameReport Roughness);

public sealed record NormalRoughnessDiagnosticResult(NormalRoughnessDiagnosticTriplet? Triplet, RenderLookCaptureError? Error);

public sealed record MetallicEnvironmentDiagnosticRequest(Authoring.DocumentToken Document, Authoring.ApplyId Apply,
    ulong Generation, ViewportCamera Camera, RenderLookExtent Extent, MaterialDiagnosticTarget Target,
    string NormalPath, string WithoutTargetEnvironmentSpecularPath, string MetallicPath, ViewportStamp? Viewport = null);

public sealed record MetallicEnvironmentDiagnosticTriplet(Authoring.DocumentToken Document, Authoring.ApplyId Apply,
    ulong Generation, MaterialDiagnosticTarget Target, AssetGuid? PackedMap,
    float MetallicFactor, bool UsesEnvironmentSpecular, AssetGuid? EnvironmentAsset,
    FrameReport Normal, FrameReport WithoutTargetEnvironmentSpecular, FrameReport Metallic);

public sealed record MetallicEnvironmentDiagnosticResult(MetallicEnvironmentDiagnosticTriplet? Triplet, RenderLookCaptureError? Error);

public sealed record DirectionalShadowDiagnosticRequest(Authoring.DocumentToken Document, Authoring.ApplyId Apply,
    ulong Generation, ViewportCamera Camera, RenderLookExtent Extent, string NormalPath,
    string WithoutDirectionalShadowsPath, ViewportStamp? Viewport = null);

public sealed record DirectionalShadowDiagnosticPair(Authoring.DocumentToken Document, Authoring.ApplyId Apply,
    ulong Generation, EntityGuid ActiveCamera, FrameReport Normal, FrameReport WithoutDirectionalShadows);

public sealed record DirectionalShadowDiagnosticResult(DirectionalShadowDiagnosticPair? Pair, RenderLookCaptureError? Error);

public enum ViewportBoundsKind { Mesh, Origin }

public sealed record ViewportBounds(EntityGuid Entity, ViewportBoundsKind Kind, Vector3 Min, Vector3 Max);

/// <summary>One Runtime scene sample. Bounds are in request order and the camera excludes any viewport override.</summary>
public sealed record ViewportNavigation(ulong SceneGeneration, ViewportCamera SceneCamera, IReadOnlyList<ViewportBounds> Bounds)
{
    public const int MaxTargets = 64;
}

public enum ViewportNavigationError
{
    InvalidRequest, SceneCameraUnavailable, TargetUnavailable, GeometryUnavailable, InvalidBounds, Unsupported, RpcFailure,
}

public sealed record ViewportNavigationFailure(ViewportNavigationError Code, EntityGuid? Target = null, string? Detail = null);

public sealed record ViewportNavigationResult(ViewportNavigation? Value, ViewportNavigationFailure? Error)
{
    public bool IsOk => Value is not null;
}

/// <summary>A world-space ray; <c>Direction</c> is a unit vector.</summary>
public sealed record Ray(Vector3 Origin, Vector3 Direction);

/// <summary>The nearest Renderable a ray hits, and how far along the ray.</summary>
public sealed record RayHit(EntityGuid Entity, float Distance);

public sealed record MaterialBindingPickRequest(Ray Ray, float MinDistance, float MaxDistance,
    ulong SceneGeneration, ViewportStamp? Viewport = null);
public sealed record MaterialBindingPick(ulong SceneGeneration, ViewportStamp? Viewport,
    EntityGuid Entity, AssetGuid Mesh, AssetGuid Material, float Distance)
{
    public const string Slot = "Renderable.materialAsset";
}
public enum MaterialBindingPickError
{
    InvalidRequest, Unavailable, Unsupported, StaleGeneration, StaleViewport, NotPresented,
    ActivePolicy, NoGeometry, Miss, Ambiguous, UnsupportedBinding, TooLarge, RpcFailure,
}
public sealed record MaterialBindingPickResult(MaterialBindingPick? Value, MaterialBindingPickError? Error);

public sealed record AlignmentFace(EntityGuid Entity, AssetGuid Mesh, uint FirstTriangle, uint SecondTriangle,
    float Distance, IReadOnlyList<Vector3> Corners, Vector3 Normal, IReadOnlyList<float> WorldMatrix)
{
    public bool SameEvidence(AlignmentFace other)
    {
        if (Entity != other.Entity || Mesh != other.Mesh || FirstTriangle != other.FirstTriangle ||
            SecondTriangle != other.SecondTriangle || Distance != other.Distance || Normal != other.Normal ||
            Corners.Count != other.Corners.Count || WorldMatrix.Count != other.WorldMatrix.Count) return false;
        for (int i = 0; i < Corners.Count; ++i)
            if (Corners[i] != other.Corners[i]) return false;
        for (int i = 0; i < WorldMatrix.Count; ++i)
            if (WorldMatrix[i] != other.WorldMatrix[i]) return false;
        return true;
    }
}
public sealed record AlignmentFaces(ulong SceneGeneration, IReadOnlyList<AlignmentFace> Faces);
public enum AlignmentFaceError { InvalidRequest, NoGeometry, Miss, UnsupportedFace, Ambiguous, TooLarge, Unsupported, RpcFailure }
public sealed record AlignmentFaceFailure(AlignmentFaceError Code, int? RayIndex = null, string? Detail = null);
public sealed record AlignmentFacesResult(AlignmentFaces? Value, AlignmentFaceFailure? Error);

/// <summary>A ray-cast's outcome: a hit or a miss (<c>Hit</c> null), or why there is no answer.</summary>
public sealed record RaycastResult(RayHit? Hit, ControlError? Error)
{
    public bool IsOk => Error is null;
}

/// <summary>Spec 0358 R4 / ADR 0392 D3: GI visual debug view &amp; telemetry control errors.</summary>
public enum GiControlError
{
    Unsupported,
    InvalidRequest,
    Refused,
    Stopped,
}

/// <summary>Spec 0358 R1: unified GI debug view indices (0..10).</summary>
public enum RemoteGiDebugView : uint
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

/// <summary>Spec 0358 R4 / ADR 0392 D3: live GI state and VRAM telemetry snapshot.</summary>
public sealed record GiState(
    bool DeferredActive,
    uint QualityTier,
    uint DiffuseMode,
    uint SpecularMode,
    uint DebugView,
    uint ActiveFlags,
    ulong DiffuseGiVramBytes,
    ulong SpecularGiVramBytes,
    uint NearRomaResolution,
    uint NearSurfaceRecords,
    uint FarSurfaceRecords,
    uint FarFieldDimX,
    uint FarFieldDimZ,
    uint FarFieldSlots,
    uint SurfelCapacity,
    uint AreaLightCount);

/// <summary>Spec 0358 R4 / ADR 0392 D3: optional live GI debug view and/or quality tier update.</summary>
public sealed record SetGiViewRequest(uint? DebugView = null, uint? QualityTier = null);

public sealed record GiStateResult(GiState? Value, GiControlError? Error)
{
    public bool IsOk => Error is null && Value is not null;
}

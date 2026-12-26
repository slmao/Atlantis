using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Atlantis.Vfx.Authoring;

public enum VfxParameterKind : byte
{
    Float = 0,
    LinearRgb = 1,
}

public enum VfxSpace : byte
{
    World = 0,
    Local = 1,
}

public enum VfxShapeKind : byte
{
    Point = 0,
    Sphere = 1,
    Cone = 2,
}

public enum VfxRenderKind : byte
{
    Billboard = 0,
    StretchedBillboard = 1,
    Ribbon = 2,
    Mesh = 3,
}

public enum VfxCollisionKind : byte
{
    None = 0,
    Bounce = 1,
    Kill = 2,
}

public enum VfxMeshShapeKind : byte
{
    None = 0,
    Cube = 1,
    Octahedron = 2,
    Shard = 3,
    Ring = 4,
}

public enum VfxBlendKind : byte
{
    PremultipliedAlpha = 0,
    Additive = 1,
}

public enum VfxProceduralKind : byte
{
    Texture = 0,
    SoftRadialGlow = 1,
    SparkStreak = 2,
    SoftSmokePuff = 3,
}

public enum VfxSubEmitterTriggerKind : byte
{
    None = 0,
    OnBirth = 1,
    OnDeath = 2,
    OnCollision = 3,
}

[JsonConverter(typeof(VfxSimulationTierJsonConverter))]
public enum VfxSimulationTierKind : byte
{
    CpuDeterministic = 0,
    GpuCompute = 1,
}

[JsonConverter(typeof(VfxDepthCollisionJsonConverter))]
public enum VfxDepthCollisionKind : byte
{
    Off = 0,
    Bounce = 1,
    Kill = 2,
}

internal sealed class VfxSimulationTierJsonConverter : JsonConverter<VfxSimulationTierKind>
{
    public override VfxSimulationTierKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int num))
        {
            return num switch
            {
                0 => VfxSimulationTierKind.CpuDeterministic,
                1 => VfxSimulationTierKind.GpuCompute,
                _ => throw new JsonException($"Invalid VfxSimulationTierKind integer '{num}'."),
            };
        }
        if (reader.TokenType == JsonTokenType.String)
        {
            string s = (reader.GetString() ?? "").Trim();
            return s.ToLowerInvariant() switch
            {
                "cpu_deterministic" or "cpudeterministic" or "cpu" => VfxSimulationTierKind.CpuDeterministic,
                "gpu_compute" or "gpucompute" or "gpu" => VfxSimulationTierKind.GpuCompute,
                _ => throw new JsonException($"Invalid VfxSimulationTierKind value '{s}'."),
            };
        }
        throw new JsonException($"Unexpected token '{reader.TokenType}' for VfxSimulationTierKind.");
    }

    public override void Write(Utf8JsonWriter writer, VfxSimulationTierKind value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value == VfxSimulationTierKind.GpuCompute ? "gpu_compute" : "cpu_deterministic");
    }
}

internal sealed class VfxDepthCollisionJsonConverter : JsonConverter<VfxDepthCollisionKind>
{
    public override VfxDepthCollisionKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int num))
        {
            return num switch
            {
                0 => VfxDepthCollisionKind.Off,
                1 => VfxDepthCollisionKind.Bounce,
                2 => VfxDepthCollisionKind.Kill,
                _ => throw new JsonException($"Invalid VfxDepthCollisionKind integer '{num}'."),
            };
        }
        if (reader.TokenType == JsonTokenType.String)
        {
            string s = (reader.GetString() ?? "").Trim();
            return s.ToLowerInvariant() switch
            {
                "off" or "none" => VfxDepthCollisionKind.Off,
                "bounce" => VfxDepthCollisionKind.Bounce,
                "kill" => VfxDepthCollisionKind.Kill,
                _ => throw new JsonException($"Invalid VfxDepthCollisionKind value '{s}'."),
            };
        }
        throw new JsonException($"Unexpected token '{reader.TokenType}' for VfxDepthCollisionKind.");
    }

    public override void Write(Utf8JsonWriter writer, VfxDepthCollisionKind value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            VfxDepthCollisionKind.Bounce => "bounce",
            VfxDepthCollisionKind.Kill => "kill",
            _ => "off",
        });
    }
}

public sealed class VfxSubEmitterRuleModel
{
    public VfxSubEmitterTriggerKind Trigger { get; set; } = VfxSubEmitterTriggerKind.OnDeath;
    public string? TargetEmitterId { get; set; }
    public uint? TargetEmitterIndex { get; set; }
    public uint SpawnCount { get; set; } = 8u;
    public float Probability { get; set; } = 1.0f;
    public float InheritVelocity { get; set; }
    public bool InheritColor { get; set; }

    public VfxSubEmitterRuleModel Clone() => new()
    {
        Trigger = Trigger,
        TargetEmitterId = TargetEmitterId,
        TargetEmitterIndex = TargetEmitterIndex,
        SpawnCount = SpawnCount,
        Probability = Probability,
        InheritVelocity = InheritVelocity,
        InheritColor = InheritColor,
    };
}

public sealed record VfxGradientStop(float Position, float R, float G, float B, float A);

// Spec 0324 R2 / ADR 0358 D2: lossless scalar keyframe for Size-over-Life curves.
public sealed record VfxCurveKey(float Time, float Value);

public sealed class VfxParameterModel
{
    public string Id { get; set; } = "intensity";
    public VfxParameterKind Type { get; set; } = VfxParameterKind.Float;
    public float[] DefaultValue { get; set; } = [1.0f, 0.0f, 0.0f, 1.0f];
    public float MinValue { get; set; } = 0.0f;
    public float MaxValue { get; set; } = 4.0f;

    public VfxParameterModel Clone() => new()
    {
        Id = Id,
        Type = Type,
        DefaultValue = (float[])DefaultValue.Clone(),
        MinValue = MinValue,
        MaxValue = MaxValue,
    };
}

public sealed class VfxEmitterModel
{
    public const int CurveSampleCount = 16;

    public string Id { get; set; } = "emitter";
    public string DisplayName { get; set; } = "Emitter";
    public bool Enabled { get; set; } = true;
    public bool AiLocked { get; set; }
    public List<string> AiEditableFields { get; set; } = [];

    public VfxSpace Space { get; set; } = VfxSpace.World;
    public VfxShapeKind EmitShape { get; set; } = VfxShapeKind.Point;
    public VfxRenderKind RenderMode { get; set; } = VfxRenderKind.Billboard;
    public VfxBlendKind BlendMode { get; set; } = VfxBlendKind.PremultipliedAlpha;
    public VfxProceduralKind ProceduralShape { get; set; } = VfxProceduralKind.SoftRadialGlow;
    public byte FlipbookCols { get; set; } = 1;
    public byte FlipbookRows { get; set; } = 1;

    public uint StartTick { get; set; }
    public uint BurstCount { get; set; } = 16;
    public float RatePerSecond { get; set; }
    public uint EmitDurationTicks { get; set; }
    public uint LoopCount { get; set; } = 1;
    public uint LoopPeriodTicks { get; set; } = 60;
    public uint Capacity { get; set; } = 64;

    public float[] LocalOffset { get; set; } = [0.0f, 0.0f, 0.0f];
    public float ShapeRadius { get; set; }
    public float ConeAngleRadians { get; set; } = 0.5f;
    public float SpeedMin { get; set; }
    public float SpeedMax { get; set; }
    public float TiltMinRadians { get; set; }
    public float TiltMaxRadians { get; set; }
    public uint LifeTicksMin { get; set; } = 30;
    public uint LifeTicksMax { get; set; } = 30;
    public float SizeMin { get; set; } = 0.25f;
    public float SizeMax { get; set; } = 0.25f;
    public float RotationMinRadians { get; set; }
    public float RotationMaxRadians { get; set; }
    public float[] BaseColorRgba { get; set; } = [1.0f, 1.0f, 1.0f, 1.0f];

    public float HdrIntensity { get; set; } = 1.0f;
    public float[] Gravity { get; set; } = [0.0f, 0.0f, 0.0f];
    public float Drag { get; set; }
    public float AngularVelocityMin { get; set; }
    public float AngularVelocityMax { get; set; }
    public float StretchFactor { get; set; } = 0.055f;
    public float StretchMinLength { get; set; } = 0.04f;
    public float FlipbookFps { get; set; }
    public float Buoyancy { get; set; }

    public float[] SizeOverLifeLut { get; set; } = MakeConstantCurve(1.0f);
    public float[] ColorOverLifeLut { get; set; } = MakeIdentityColorLut();

    // Spec 0298 R7 / ADR 0333 D5: optional lossless multi-stop RGBA source (omitted when null for bit-identical .vfx.json/.avfx v5).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<VfxGradientStop>? ColorStops { get; set; }

    // Spec 0324 R2 / ADR 0358 D2: optional lossless 2-8 keyframe Size-over-Life source (omitted when null for bit-identical legacy JSON & semantic hash).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<VfxCurveKey>? SizeKeys { get; set; }

    public uint TextureSlotIndex { get; set; }
    // Spec 0316 R1 / ADR 0350 D1: optional project texture bindings (omitted when null/default for bit-identical legacy JSON & semantic hash).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TextureAssetPath { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TextureAssetGuid { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TextureNearestFilter { get; set; }
    public float IntensityParamWeight { get; set; } = 1.0f;
    public float TintParamWeight { get; set; } = 1.0f;

    // Spec 0285 (F2 / .avfx v2) additive fields:
    public bool FlipbookBlend { get; set; }
    public float SoftFadeMeters { get; set; }
    public uint RibbonMaxPoints { get; set; } = 32u;
    public float RibbonMinSegmentDist { get; set; } = 0.08f;
    public float RibbonTeleportDist { get; set; } = 4.0f;
    public float RibbonUvTileLength { get; set; } = 1.0f;
    public float RibbonWidth { get; set; } = 0.25f;

    // Spec 0289 (F3 / .avfx v3) additive fields:
    public bool TriggeredOnly { get; set; }
    public float LightingInfluence { get; set; }
    public float FogInfluence { get; set; }
    public List<VfxSubEmitterRuleModel> SubEmitters { get; set; } = [];

    // Spec 0290 (F4 / .avfx v4) additive fields:
    public float TurbulenceStrength { get; set; }
    public float TurbulenceFrequency { get; set; } = 1.0f;
    public float TurbulenceScrollSpeed { get; set; } = 0.5f;
    public float VortexStrength { get; set; }
    public float VortexPull { get; set; }
    public VfxCollisionKind CollisionMode { get; set; } = VfxCollisionKind.None;
    public float CollisionPlaneY { get; set; }
    public float CollisionBounce { get; set; } = 0.45f;
    public float CollisionFriction { get; set; } = 0.25f;
    public float CollisionRadius { get; set; } = 0.05f;
    public VfxMeshShapeKind MeshShape { get; set; } = VfxMeshShapeKind.None;
    public float[] MeshScale { get; set; } = [1.0f, 1.0f, 1.0f];
    public float[] SpinAxis { get; set; } = [0.0f, 1.0f, 0.0f];

    // Spec 0291 (F5 / .avfx v5) additive fields:
    public VfxSimulationTierKind SimulationTier { get; set; } = VfxSimulationTierKind.CpuDeterministic;
    public VfxDepthCollisionKind DepthCollisionMode { get; set; } = VfxDepthCollisionKind.Off;
    public float DepthCollisionThickness { get; set; } = 0.35f;
    public string? CustomMeshAssetGuid { get; set; }

    public static float[] MakeConstantCurve(float value)
    {
        var arr = new float[CurveSampleCount];
        Array.Fill(arr, value);
        return arr;
    }

    public static float[] MakeIdentityColorLut()
    {
        var arr = new float[CurveSampleCount * 4];
        Array.Fill(arr, 1.0f);
        return arr;
    }

    // Spec 0307 R1: Creates a compiler-clean, simulation-ready emitter preset for interactive Studio authoring.
    public static VfxEmitterModel CreatePreset(string presetKind, string emitterId)
    {
        string id = string.IsNullOrWhiteSpace(emitterId) ? "emitter" : emitterId.Trim();
        string norm = (presetKind ?? "Billboard").Trim().ToLowerInvariant();
        VfxEmitterModel em = norm switch
        {
            "stretched" or "stretchedbillboard" or "sparks" => new VfxEmitterModel
            {
                Id = id,
                DisplayName = id,
                EmitShape = VfxShapeKind.Cone,
                RenderMode = VfxRenderKind.StretchedBillboard,
                BlendMode = VfxBlendKind.Additive,
                ProceduralShape = VfxProceduralKind.SparkStreak,
                BurstCount = 24,
                Capacity = 64,
                LifeTicksMin = 18,
                LifeTicksMax = 34,
                SpeedMin = 3.0f,
                SpeedMax = 6.0f,
                SizeMin = 0.08f,
                SizeMax = 0.14f,
                Gravity = [0.0f, -9.8f, 0.0f],
                CollisionMode = VfxCollisionKind.Bounce,
                CollisionBounce = 0.55f,
                HdrIntensity = 2.4f,
                BaseColorRgba = [1.0f, 0.78f, 0.36f, 1.0f],
                ColorStops =
                [
                    new(0.0f, 1.0f, 0.96f, 0.80f, 1.0f),
                    new(0.45f, 1.0f, 0.58f, 0.20f, 0.92f),
                    new(1.0f, 0.55f, 0.14f, 0.06f, 0.0f),
                ],
            },
            "ribbon" or "trail" => new VfxEmitterModel
            {
                Id = id,
                DisplayName = id,
                EmitShape = VfxShapeKind.Point,
                RenderMode = VfxRenderKind.Ribbon,
                BlendMode = VfxBlendKind.Additive,
                ProceduralShape = VfxProceduralKind.SoftRadialGlow,
                BurstCount = 1,
                Capacity = 8,
                LifeTicksMin = 42,
                LifeTicksMax = 42,
                SpeedMin = 2.2f,
                SpeedMax = 2.6f,
                SizeMin = 0.24f,
                SizeMax = 0.24f,
                VortexStrength = 4.0f,
                RibbonMaxPoints = 32,
                RibbonWidth = 0.26f,
                HdrIntensity = 2.0f,
                BaseColorRgba = [0.42f, 0.84f, 1.0f, 1.0f],
                ColorStops =
                [
                    new(0.0f, 0.92f, 0.98f, 1.0f, 1.0f),
                    new(0.55f, 0.35f, 0.78f, 1.0f, 0.82f),
                    new(1.0f, 0.20f, 0.38f, 0.95f, 0.0f),
                ],
            },
            "mesh" or "3dmesh" => new VfxEmitterModel
            {
                Id = id,
                DisplayName = id,
                EmitShape = VfxShapeKind.Cone,
                RenderMode = VfxRenderKind.Mesh,
                MeshShape = VfxMeshShapeKind.Cube,
                BlendMode = VfxBlendKind.PremultipliedAlpha,
                ProceduralShape = VfxProceduralKind.Texture,
                BurstCount = 12,
                Capacity = 32,
                LifeTicksMin = 36,
                LifeTicksMax = 56,
                SpeedMin = 2.5f,
                SpeedMax = 4.8f,
                SizeMin = 0.22f,
                SizeMax = 0.34f,
                Gravity = [0.0f, -9.8f, 0.0f],
                CollisionMode = VfxCollisionKind.Bounce,
                CollisionBounce = 0.48f,
                LightingInfluence = 0.85f,
                HdrIntensity = 1.1f,
                BaseColorRgba = [0.55f, 0.88f, 0.72f, 1.0f],
                ColorStops =
                [
                    new(0.0f, 0.78f, 0.98f, 0.86f, 1.0f),
                    new(0.65f, 0.36f, 0.74f, 0.95f, 0.95f),
                    new(1.0f, 0.28f, 0.38f, 0.62f, 0.0f),
                ],
            },
            "gpucompute" or "gpu" => new VfxEmitterModel
            {
                Id = id,
                DisplayName = id,
                EmitShape = VfxShapeKind.Sphere,
                ShapeRadius = 0.6f,
                RenderMode = VfxRenderKind.StretchedBillboard,
                SimulationTier = VfxSimulationTierKind.GpuCompute,
                BlendMode = VfxBlendKind.Additive,
                ProceduralShape = VfxProceduralKind.SparkStreak,
                BurstCount = 128,
                RatePerSecond = 180.0f,
                EmitDurationTicks = 60,
                Capacity = 512,
                LifeTicksMin = 32,
                LifeTicksMax = 54,
                SpeedMin = 1.6f,
                SpeedMax = 3.8f,
                SizeMin = 0.08f,
                SizeMax = 0.14f,
                Gravity = [0.0f, 1.4f, 0.0f],
                TurbulenceStrength = 2.2f,
                VortexStrength = 3.0f,
                DepthCollisionMode = VfxDepthCollisionKind.Bounce,
                DepthCollisionThickness = 0.25f,
                HdrIntensity = 2.4f,
                BaseColorRgba = [1.0f, 0.62f, 0.22f, 1.0f],
                ColorStops =
                [
                    new(0.0f, 1.0f, 0.92f, 0.70f, 1.0f),
                    new(0.45f, 1.0f, 0.50f, 0.16f, 0.92f),
                    new(1.0f, 0.45f, 0.10f, 0.06f, 0.0f),
                ],
            },
            _ => new VfxEmitterModel
            {
                Id = id,
                DisplayName = id,
                EmitShape = VfxShapeKind.Cone,
                RenderMode = VfxRenderKind.Billboard,
                BlendMode = VfxBlendKind.Additive,
                ProceduralShape = VfxProceduralKind.SoftRadialGlow,
                BurstCount = 16,
                Capacity = 64,
                LifeTicksMin = 24,
                LifeTicksMax = 38,
                SpeedMin = 1.2f,
                SpeedMax = 3.2f,
                SizeMin = 0.24f,
                SizeMax = 0.42f,
                Gravity = [0.0f, 0.4f, 0.0f],
                HdrIntensity = 1.6f,
                BaseColorRgba = [0.46f, 0.82f, 1.0f, 0.92f],
                ColorStops =
                [
                    new(0.0f, 0.92f, 0.98f, 1.0f, 0.95f),
                    new(0.5f, 0.36f, 0.76f, 1.0f, 0.72f),
                    new(1.0f, 0.18f, 0.36f, 0.85f, 0.0f),
                ],
            },
        };
        if (em.ColorStops is { Count: >= 2 })
        {
            em.ColorOverLifeLut = BuildColorLutFromStops(em.ColorStops);
        }
        em.AiEditableFields = ["count", "lifeTicks", "hdrIntensity"];
        return em;
    }

    public static float[] BuildColorLutFromStops(IReadOnlyList<VfxGradientStop> stops)
    {
        var lut = new float[CurveSampleCount * 4];
        if (stops is null || stops.Count == 0)
        {
            Array.Fill(lut, 1.0f);
            return lut;
        }

        VfxGradientStop[] sorted = stops
            .Select(static s => new VfxGradientStop(
                Math.Clamp(s.Position, 0.0f, 1.0f),
                Math.Clamp(s.R, 0.0f, 1.0f),
                Math.Clamp(s.G, 0.0f, 1.0f),
                Math.Clamp(s.B, 0.0f, 1.0f),
                Math.Clamp(s.A, 0.0f, 1.0f)))
            .OrderBy(static s => s.Position)
            .ToArray();

        for (int i = 0; i < CurveSampleCount; ++i)
        {
            float u = i / (float)(CurveSampleCount - 1);
            VfxGradientStop left = sorted[0];
            VfxGradientStop right = sorted[^1];
            if (u <= left.Position)
            {
                right = left;
            }
            else if (u >= right.Position)
            {
                left = right;
            }
            else
            {
                for (int s = 0; s + 1 < sorted.Length; ++s)
                {
                    if (u >= sorted[s].Position && u <= sorted[s + 1].Position)
                    {
                        left = sorted[s];
                        right = sorted[s + 1];
                        break;
                    }
                }
            }

            float span = right.Position - left.Position;
            float t = span > 1e-5f ? Math.Clamp((u - left.Position) / span, 0.0f, 1.0f) : 0.0f;
            lut[i * 4 + 0] = left.R + (right.R - left.R) * t;
            lut[i * 4 + 1] = left.G + (right.G - left.G) * t;
            lut[i * 4 + 2] = left.B + (right.B - left.B) * t;
            lut[i * 4 + 3] = left.A + (right.A - left.A) * t;
        }
        return lut;
    }

    // Spec 0298 R7: Peak-preserving adaptive stop extraction for legacy LUT-only emitters without ColorStops.
    public static List<VfxGradientStop> ExtractAdaptiveColorStops(float[]? lut64, int maxStops = 8)
    {
        if (lut64 is null || lut64.Length != CurveSampleCount * 4)
        {
            return
            [
                new VfxGradientStop(0.0f, 1.0f, 1.0f, 1.0f, 1.0f),
                new VfxGradientStop(0.5f, 1.0f, 0.8f, 0.4f, 0.85f),
                new VfxGradientStop(1.0f, 0.6f, 0.2f, 0.1f, 0.0f),
            ];
        }

        int cap = Math.Clamp(maxStops, 2, CurveSampleCount);
        var selected = new List<int> { 0, CurveSampleCount - 1 };

        while (selected.Count < cap)
        {
            int bestIdx = -1;
            float bestErr = 0.02f;

            for (int seg = 0; seg + 1 < selected.Count; ++seg)
            {
                int i0 = selected[seg];
                int i1 = selected[seg + 1];
                for (int i = i0 + 1; i < i1; ++i)
                {
                    float t = (i - i0) / (float)(i1 - i0);
                    float maxChErr = 0.0f;
                    for (int c = 0; c < 4; ++c)
                    {
                        float v0 = Math.Clamp(lut64[i0 * 4 + c], 0.0f, 1.0f);
                        float v1 = Math.Clamp(lut64[i1 * 4 + c], 0.0f, 1.0f);
                        float pred = v0 + (v1 - v0) * t;
                        float actual = Math.Clamp(lut64[i * 4 + c], 0.0f, 1.0f);
                        float err = MathF.Abs(actual - pred);
                        if (err > maxChErr) maxChErr = err;
                    }
                    if (maxChErr > bestErr)
                    {
                        bestErr = maxChErr;
                        bestIdx = i;
                    }
                }
            }

            if (bestIdx < 0) break;
            selected.Add(bestIdx);
            selected.Sort();
        }

        var stops = new List<VfxGradientStop>(selected.Count);
        foreach (int idx in selected)
        {
            float pos = idx / (float)(CurveSampleCount - 1);
            stops.Add(new VfxGradientStop(
                pos,
                Math.Clamp(lut64[idx * 4 + 0], 0.0f, 1.0f),
                Math.Clamp(lut64[idx * 4 + 1], 0.0f, 1.0f),
                Math.Clamp(lut64[idx * 4 + 2], 0.0f, 1.0f),
                Math.Clamp(lut64[idx * 4 + 3], 0.0f, 1.0f)));
        }
        return stops;
    }

    // Spec 0324 R2 / ADR 0358 D2: Deterministic 2-8 keyframe scalar curve rasterizer -> 16-sample SizeOverLifeLut.
    public static float[] BuildSizeLutFromKeys(IReadOnlyList<VfxCurveKey>? keys)
    {
        if (keys is null || keys.Count == 0)
        {
            return MakeConstantCurve(1.0f);
        }

        VfxCurveKey[] sorted = keys
            .Select(static k => new VfxCurveKey(
                Math.Clamp(float.IsFinite(k.Time) ? k.Time : 0.0f, 0.0f, 1.0f),
                Math.Clamp(float.IsFinite(k.Value) ? k.Value : 1.0f, 0.02f, 16.0f)))
            .OrderBy(static k => k.Time)
            .ToArray();

        var lut = new float[CurveSampleCount];
        for (int i = 0; i < CurveSampleCount; ++i)
        {
            float u = i / (float)(CurveSampleCount - 1);
            VfxCurveKey left = sorted[0];
            VfxCurveKey right = sorted[^1];
            if (u <= left.Time)
            {
                right = left;
            }
            else if (u >= right.Time)
            {
                left = right;
            }
            else
            {
                for (int k = 0; k + 1 < sorted.Length; ++k)
                {
                    if (u >= sorted[k].Time && u <= sorted[k + 1].Time)
                    {
                        left = sorted[k];
                        right = sorted[k + 1];
                        break;
                    }
                }
            }

            float span = right.Time - left.Time;
            float t = span > 1e-5f ? Math.Clamp((u - left.Time) / span, 0.0f, 1.0f) : 0.0f;
            lut[i] = MathF.Max(0.02f, left.Value + (right.Value - left.Value) * t);
        }
        return lut;
    }

    // Spec 0324 R2: Peak-preserving adaptive keyframe extraction for legacy LUT-only emitters without SizeKeys.
    public static List<VfxCurveKey> ExtractAdaptiveSizeKeys(float[]? lut16, int maxKeys = 8)
    {
        if (lut16 is null || lut16.Length != CurveSampleCount)
        {
            return
            [
                new VfxCurveKey(0.0f, 1.0f),
                new VfxCurveKey(1.0f, 1.0f),
            ];
        }

        int cap = Math.Clamp(maxKeys, 2, CurveSampleCount);
        var selected = new List<int> { 0, CurveSampleCount - 1 };

        while (selected.Count < cap)
        {
            int bestIdx = -1;
            float bestErr = 0.02f;

            for (int seg = 0; seg + 1 < selected.Count; ++seg)
            {
                int i0 = selected[seg];
                int i1 = selected[seg + 1];
                float v0 = Math.Clamp(float.IsFinite(lut16[i0]) ? lut16[i0] : 1.0f, 0.02f, 16.0f);
                float v1 = Math.Clamp(float.IsFinite(lut16[i1]) ? lut16[i1] : 1.0f, 0.02f, 16.0f);
                for (int i = i0 + 1; i < i1; ++i)
                {
                    float t = (i - i0) / (float)(i1 - i0);
                    float pred = v0 + (v1 - v0) * t;
                    float actual = Math.Clamp(float.IsFinite(lut16[i]) ? lut16[i] : 1.0f, 0.02f, 16.0f);
                    float err = MathF.Abs(actual - pred);
                    if (err > bestErr)
                    {
                        bestErr = err;
                        bestIdx = i;
                    }
                }
            }

            if (bestIdx < 0) break;
            selected.Add(bestIdx);
            selected.Sort();
        }

        var keys = new List<VfxCurveKey>(selected.Count);
        foreach (int idx in selected)
        {
            float t = MathF.Round(idx / (float)(CurveSampleCount - 1), 3);
            float v = Math.Clamp(float.IsFinite(lut16[idx]) ? lut16[idx] : 1.0f, 0.02f, 16.0f);
            keys.Add(new VfxCurveKey(t, MathF.Round(v, 3)));
        }
        return keys;
    }

    public VfxEmitterModel Clone() => new()
    {
        Id = Id,
        DisplayName = DisplayName,
        Enabled = Enabled,
        AiLocked = AiLocked,
        AiEditableFields = [.. AiEditableFields],
        Space = Space,
        EmitShape = EmitShape,
        RenderMode = RenderMode,
        BlendMode = BlendMode,
        ProceduralShape = ProceduralShape,
        FlipbookCols = FlipbookCols,
        FlipbookRows = FlipbookRows,
        StartTick = StartTick,
        BurstCount = BurstCount,
        RatePerSecond = RatePerSecond,
        EmitDurationTicks = EmitDurationTicks,
        LoopCount = LoopCount,
        LoopPeriodTicks = LoopPeriodTicks,
        Capacity = Capacity,
        LocalOffset = (float[])LocalOffset.Clone(),
        ShapeRadius = ShapeRadius,
        ConeAngleRadians = ConeAngleRadians,
        SpeedMin = SpeedMin,
        SpeedMax = SpeedMax,
        TiltMinRadians = TiltMinRadians,
        TiltMaxRadians = TiltMaxRadians,
        LifeTicksMin = LifeTicksMin,
        LifeTicksMax = LifeTicksMax,
        SizeMin = SizeMin,
        SizeMax = SizeMax,
        RotationMinRadians = RotationMinRadians,
        RotationMaxRadians = RotationMaxRadians,
        BaseColorRgba = (float[])BaseColorRgba.Clone(),
        HdrIntensity = HdrIntensity,
        Gravity = (float[])Gravity.Clone(),
        Drag = Drag,
        AngularVelocityMin = AngularVelocityMin,
        AngularVelocityMax = AngularVelocityMax,
        StretchFactor = StretchFactor,
        StretchMinLength = StretchMinLength,
        FlipbookFps = FlipbookFps,
        Buoyancy = Buoyancy,
        SizeOverLifeLut = (float[])SizeOverLifeLut.Clone(),
        ColorOverLifeLut = (float[])ColorOverLifeLut.Clone(),
        ColorStops = ColorStops?.Select(static s => s with { }).ToList(),
        SizeKeys = SizeKeys?.Select(static k => k with { }).ToList(),
        TextureSlotIndex = TextureSlotIndex,
        TextureAssetPath = TextureAssetPath,
        TextureAssetGuid = TextureAssetGuid,
        TextureNearestFilter = TextureNearestFilter,
        IntensityParamWeight = IntensityParamWeight,
        TintParamWeight = TintParamWeight,
        FlipbookBlend = FlipbookBlend,
        SoftFadeMeters = SoftFadeMeters,
        RibbonMaxPoints = RibbonMaxPoints,
        RibbonMinSegmentDist = RibbonMinSegmentDist,
        RibbonTeleportDist = RibbonTeleportDist,
        RibbonUvTileLength = RibbonUvTileLength,
        RibbonWidth = RibbonWidth,
        TriggeredOnly = TriggeredOnly,
        LightingInfluence = LightingInfluence,
        FogInfluence = FogInfluence,
        SubEmitters = SubEmitters.Select(static r => r.Clone()).ToList(),
        TurbulenceStrength = TurbulenceStrength,
        TurbulenceFrequency = TurbulenceFrequency,
        TurbulenceScrollSpeed = TurbulenceScrollSpeed,
        VortexStrength = VortexStrength,
        VortexPull = VortexPull,
        CollisionMode = CollisionMode,
        CollisionPlaneY = CollisionPlaneY,
        CollisionBounce = CollisionBounce,
        CollisionFriction = CollisionFriction,
        CollisionRadius = CollisionRadius,
        MeshShape = MeshShape,
        MeshScale = (float[])MeshScale.Clone(),
        SpinAxis = (float[])SpinAxis.Clone(),
        SimulationTier = SimulationTier,
        DepthCollisionMode = DepthCollisionMode,
        DepthCollisionThickness = DepthCollisionThickness,
        CustomMeshAssetGuid = CustomMeshAssetGuid,
    };
}

// Versioned authoring source document (*.vfx.json, schema atlantis.vfx/1) (Spec 0278 R5 / ADR 0315 D1).
public sealed class VfxEffectDocument
{
    public const string CurrentSchema = "atlantis.vfx/1";

    public string Schema { get; set; } = CurrentSchema;
    public string Id { get; set; } = "fx.untitled";
    public string AssetGuid { get; set; } = Guid.NewGuid().ToString("D");
    public string DisplayName { get; set; } = "Untitled Effect";
    public uint TickHz { get; set; } = 60u;
    public uint Seed { get; set; } = 42u;
    public bool IsSharedTemplate { get; set; }
    public float[] BoundsMin { get; set; } = [-3.0f, -0.5f, -3.0f];
    public float[] BoundsMax { get; set; } = [3.0f, 4.0f, 3.0f];
    public List<VfxParameterModel> Parameters { get; set; } = [];
    public List<VfxEmitterModel> Emitters { get; set; } = [];

    [JsonIgnore]
    public string? ReadOnlyReason { get; set; }

    public bool IsReadOnly => !string.IsNullOrEmpty(ReadOnlyReason);

    public VfxEmitterModel? FindEmitter(string emitterId) =>
        Emitters.FirstOrDefault(e => string.Equals(e.Id, emitterId, StringComparison.Ordinal));

    public VfxEffectDocument Clone() => new()
    {
        Schema = Schema,
        Id = Id,
        AssetGuid = AssetGuid,
        DisplayName = DisplayName,
        TickHz = TickHz,
        Seed = Seed,
        IsSharedTemplate = IsSharedTemplate,
        BoundsMin = (float[])BoundsMin.Clone(),
        BoundsMax = (float[])BoundsMax.Clone(),
        Parameters = Parameters.Select(static p => p.Clone()).ToList(),
        Emitters = Emitters.Select(static e => e.Clone()).ToList(),
        ReadOnlyReason = ReadOnlyReason,
    };

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters =
        {
            new VfxSimulationTierJsonConverter(),
            new VfxDepthCollisionJsonConverter(),
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
        },
    };

    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters =
        {
            new VfxSimulationTierJsonConverter(),
            new VfxDepthCollisionJsonConverter(),
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
        },
    };

    public string Serialize(bool indented = true) =>
        JsonSerializer.Serialize(this, indented ? SerializerOptions : CompactOptions);

    public static VfxEffectDocument Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Empty VFX document JSON.");

        using JsonDocument probe = JsonDocument.Parse(json);
        if (probe.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("VFX document root must be a JSON object.");

        string schema = probe.RootElement.TryGetProperty("schema", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String
            ? sEl.GetString() ?? ""
            : "";

        VfxEffectDocument? doc = JsonSerializer.Deserialize<VfxEffectDocument>(json, SerializerOptions);
        if (doc is null)
            throw new InvalidDataException("Failed to deserialize VFX document.");

        if (!string.Equals(schema, CurrentSchema, StringComparison.Ordinal))
        {
            doc.Schema = schema;
            doc.ReadOnlyReason = $"UnknownSchemaVersion: expected '{CurrentSchema}', found '{schema}'. Opened read-only to prevent field loss.";
        }
        return doc;
    }

    public string ComputeSemanticHash()
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(Serialize(indented: false));
        return Convert.ToHexStringLower(SHA256.HashData(utf8));
    }

    public static uint ComputeStableHash(string text)
    {
        uint hash = 2166136261u;
        foreach (byte b in Encoding.UTF8.GetBytes(text))
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return hash == 0u ? 1u : hash;
    }

    // Deterministic RFC-4122 v5 UUID string derived from a VFX documentId (Spec 0314 R1 / ADR 0348 D2).
    // Matches Atlantis.Engine.VfxPackageLoader.DeriveEffectGuid byte-for-byte without cross-assembly reference.
    public static string DeriveEffectGuidString(string documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            throw new ArgumentException("VFX documentId must be non-empty.", nameof(documentId));
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("atlantis.vfx.effect.guid/1:" + documentId.Trim()));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true).ToString("D");
    }

    // Reference Tidefront Metal Impact template matching Atlantis_VFX_V1_Plan.md Table 8.1 and Coediting Demo.
    public static VfxEffectDocument CreateImpactMetal(uint smokeCount = 24u, uint smokeLifeTicks = 54u, bool isSharedTemplate = false)
    {
        var flash = new VfxEmitterModel
        {
            Id = "flash",
            DisplayName = "闂厜 Flash",
            Enabled = true,
            AiLocked = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Point,
            RenderMode = VfxRenderKind.Billboard,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.SoftRadialGlow,
            StartTick = 0u,
            BurstCount = 1u,
            LoopCount = 1u,
            LoopPeriodTicks = 72u,
            Capacity = 4u,
            LocalOffset = [0.0f, 0.08f, 0.0f],
            LifeTicksMin = 6u,
            LifeTicksMax = 6u,
            SizeMin = 1.45f,
            SizeMax = 1.45f,
            BaseColorRgba = [1.0f, 0.88f, 0.62f, 1.0f],
            HdrIntensity = 4.5f,
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            flash.SizeOverLifeLut[i] = 0.75f + 0.65f * u;
            flash.ColorOverLifeLut[i * 4 + 3] = MathF.Pow(1.0f - u, 1.6f);
        }

        var sparks = new VfxEmitterModel
        {
            Id = "sparks",
            DisplayName = "鐏槦 Sparks",
            Enabled = true,
            AiLocked = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Cone,
            RenderMode = VfxRenderKind.StretchedBillboard,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.SparkStreak,
            StartTick = 0u,
            BurstCount = 48u,
            LoopCount = 1u,
            LoopPeriodTicks = 72u,
            Capacity = 128u,
            LocalOffset = [0.0f, 0.04f, 0.0f],
            ConeAngleRadians = 1.2f,
            SpeedMin = 2.7f,
            SpeedMax = 14.5f,
            TiltMinRadians = 0.08f,
            TiltMaxRadians = 1.20f,
            LifeTicksMin = 36u,
            LifeTicksMax = 36u,
            SizeMin = 0.035f,
            SizeMax = 0.075f,
            BaseColorRgba = [1.0f, 0.62f, 0.16f, 1.0f],
            HdrIntensity = 5.0f,
            Gravity = [0.0f, -18.0f, 0.0f],
            Drag = 1.4f,
            StretchFactor = 0.055f,
            StretchMinLength = 0.08f,
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            sparks.SizeOverLifeLut[i] = 1.0f - 0.35f * u;
            sparks.ColorOverLifeLut[i * 4 + 0] = 1.0f;
            sparks.ColorOverLifeLut[i * 4 + 1] = MathF.Max(0.25f, 1.0f - 0.55f * u);
            sparks.ColorOverLifeLut[i * 4 + 2] = MathF.Max(0.05f, 0.85f - 0.80f * u);
            sparks.ColorOverLifeLut[i * 4 + 3] = MathF.Max(0.0f, 1.0f - MathF.Pow(u, 2.1f));
        }

        var smoke = new VfxEmitterModel
        {
            Id = "smoke",
            DisplayName = "鐑熷皹 Smoke",
            Enabled = true,
            AiLocked = false,
            AiEditableFields = ["count", "lifeTicks"],
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Sphere,
            RenderMode = VfxRenderKind.Billboard,
            BlendMode = VfxBlendKind.PremultipliedAlpha,
            ProceduralShape = VfxProceduralKind.SoftSmokePuff,
            StartTick = 0u,
            BurstCount = smokeCount,
            LoopCount = 1u,
            LoopPeriodTicks = 72u,
            Capacity = Math.Max(64u, smokeCount),
            LocalOffset = [0.0f, 0.12f, 0.0f],
            ShapeRadius = 0.22f,
            SpeedMin = 0.7f,
            SpeedMax = 2.6f,
            TiltMinRadians = 0.12f,
            TiltMaxRadians = 1.15f,
            LifeTicksMin = Math.Max(1u, smokeLifeTicks),
            LifeTicksMax = Math.Max(1u, smokeLifeTicks),
            SizeMin = 0.45f,
            SizeMax = 0.95f,
            RotationMinRadians = 0.0f,
            RotationMaxRadians = 6.2831853f,
            BaseColorRgba = [0.36f, 0.40f, 0.46f, 0.68f],
            HdrIntensity = 1.0f,
            Gravity = [0.25f, 0.35f, 0.0f],
            Drag = 2.6f,
            AngularVelocityMin = -1.1f,
            AngularVelocityMax = 1.1f,
            Buoyancy = 0.55f,
            TintParamWeight = 0.25f,
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            smoke.SizeOverLifeLut[i] = 0.55f + 1.15f * (1.0f - MathF.Exp(-u * 3.1f));
            smoke.ColorOverLifeLut[i * 4 + 3] = MathF.Pow(1.0f - u, 1.5f);
        }

        return new VfxEffectDocument
        {
            Schema = CurrentSchema,
            Id = "fx.impact_metal",
            AssetGuid = "6a7f9020-3d81-4e7b-b012-712345678901",
            DisplayName = "閲戝睘鎾炲嚮 Impact_Metal",
            TickHz = 60u,
            Seed = 42u,
            IsSharedTemplate = isSharedTemplate,
            BoundsMin = [-4.0f, -0.25f, -4.0f],
            BoundsMax = [4.0f, 4.5f, 4.0f],
            Parameters =
            [
                new() { Id = "intensity", Type = VfxParameterKind.Float, DefaultValue = [1.0f, 0.0f, 0.0f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
                new() { Id = "tint", Type = VfxParameterKind.LinearRgb, DefaultValue = [1.0f, 0.8f, 0.55f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
            ],
            Emitters = [flash, sparks, smoke],
        };
    }

    public static VfxEffectDocument CreateMuzzleFlash()
    {
        var core = new VfxEmitterModel
        {
            Id = "muzzle_core",
            DisplayName = "鏋彛鐏悆 Muzzle Core",
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.SoftRadialGlow,
            BurstCount = 2u,
            LifeTicksMin = 4u,
            LifeTicksMax = 5u,
            SizeMin = 0.65f,
            SizeMax = 0.85f,
            BaseColorRgba = [1.0f, 0.78f, 0.35f, 1.0f],
            HdrIntensity = 5.5f,
            Capacity = 8u,
        };
        var sparks = new VfxEmitterModel
        {
            Id = "muzzle_sparks",
            DisplayName = "鍠峰皠鐏槦 Muzzle Sparks",
            EmitShape = VfxShapeKind.Cone,
            RenderMode = VfxRenderKind.StretchedBillboard,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.SparkStreak,
            BurstCount = 16u,
            SpeedMin = 5.0f,
            SpeedMax = 12.0f,
            TiltMinRadians = 0.2f,
            TiltMaxRadians = 1.0f,
            LifeTicksMin = 10u,
            LifeTicksMax = 16u,
            SizeMin = 0.025f,
            SizeMax = 0.05f,
            BaseColorRgba = [1.0f, 0.65f, 0.2f, 1.0f],
            HdrIntensity = 4.0f,
            Drag = 2.0f,
            Capacity = 32u,
        };
        return new VfxEffectDocument
        {
            Id = "fx.muzzle_flash",
            DisplayName = "鏋彛鐏厜 Muzzle_Flash",
            Seed = 7u,
            Emitters = [core, sparks],
        };
    }

    public static VfxEffectDocument CreateSmokeColumn()
    {
        var plume = new VfxEmitterModel
        {
            Id = "plume",
            DisplayName = "鎸佺画鐑熸煴 Plume",
            EmitShape = VfxShapeKind.Sphere,
            BlendMode = VfxBlendKind.PremultipliedAlpha,
            ProceduralShape = VfxProceduralKind.SoftSmokePuff,
            BurstCount = 0u,
            RatePerSecond = 15.0f,
            EmitDurationTicks = 60u,
            LoopCount = 0u,
            LoopPeriodTicks = 60u,
            Capacity = 64u,
            ShapeRadius = 0.25f,
            SpeedMin = 0.4f,
            SpeedMax = 1.1f,
            TiltMinRadians = 1.1f,
            TiltMaxRadians = 1.55f,
            LifeTicksMin = 90u,
            LifeTicksMax = 120u,
            SizeMin = 0.45f,
            SizeMax = 0.85f,
            RotationMaxRadians = 6.2831853f,
            BaseColorRgba = [0.30f, 0.33f, 0.38f, 0.60f],
            Gravity = [0.3f, 0.6f, 0.0f],
            Drag = 0.9f,
            AngularVelocityMin = -0.6f,
            AngularVelocityMax = 0.6f,
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            plume.SizeOverLifeLut[i] = 0.6f + 1.4f * u;
            plume.ColorOverLifeLut[i * 4 + 3] = MathF.Min(1.0f, u * 5.0f) * MathF.Pow(1.0f - u, 1.4f);
        }
        return new VfxEffectDocument
        {
            Id = "fx.smoke_column",
            DisplayName = "鎸佺画鐑熸煴 Smoke_Column",
            Seed = 101u,
            BoundsMin = [-2.5f, 0.0f, -2.5f],
            BoundsMax = [2.5f, 8.0f, 2.5f],
            Emitters = [plume],
        };
    }

    public static VfxEffectDocument CreateFireLoop()
    {
        var flame = new VfxEmitterModel
        {
            Id = "flame",
            DisplayName = "鐏劙 Flame",
            EmitShape = VfxShapeKind.Sphere,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.SoftRadialGlow,
            BurstCount = 0u,
            RatePerSecond = 24.0f,
            EmitDurationTicks = 60u,
            LoopCount = 0u,
            LoopPeriodTicks = 60u,
            Capacity = 64u,
            ShapeRadius = 0.2f,
            SpeedMin = 0.8f,
            SpeedMax = 1.8f,
            TiltMinRadians = 1.15f,
            TiltMaxRadians = 1.55f,
            LifeTicksMin = 24u,
            LifeTicksMax = 36u,
            SizeMin = 0.35f,
            SizeMax = 0.65f,
            BaseColorRgba = [1.0f, 0.45f, 0.08f, 0.85f],
            HdrIntensity = 3.2f,
            Buoyancy = 1.5f,
            Drag = 1.2f,
        };
        return new VfxEffectDocument
        {
            Id = "fx.fire_loop",
            DisplayName = "寰幆鐏劙 Fire_Loop",
            Seed = 19u,
            Emitters = [flame],
        };
    }

    public static VfxEffectDocument CreateBlank(string id = "fx.new_effect")
    {
        return new VfxEffectDocument
        {
            Id = id,
            DisplayName = id,
            Emitters =
            [
                new VfxEmitterModel
                {
                    Id = "main",
                    DisplayName = "Main Emitter",
                    BurstCount = 12u,
                    LifeTicksMin = 30u,
                    LifeTicksMax = 30u,
                    SpeedMin = 1.0f,
                    SpeedMax = 3.0f,
                    TiltMinRadians = 0.2f,
                    TiltMaxRadians = 1.2f,
                    BlendMode = VfxBlendKind.Additive,
                    ProceduralShape = VfxProceduralKind.SoftRadialGlow,
                },
            ],
        };
    }

    public static VfxEffectDocument CreateRibbonTrail()
    {
        var trail = new VfxEmitterModel
        {
            Id = "trail",
            DisplayName = "鎷栧熬 Trail",
            Enabled = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Point,
            RenderMode = VfxRenderKind.Ribbon,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.Texture,
            StartTick = 0u,
            BurstCount = 0u,
            RatePerSecond = 0.0f,
            EmitDurationTicks = 60u,
            LoopCount = 0u,
            LoopPeriodTicks = 60u,
            Capacity = 64u,
            LifeTicksMin = 30u,
            LifeTicksMax = 30u,
            SizeMin = 0.30f,
            SizeMax = 0.30f,
            BaseColorRgba = [0.35f, 0.85f, 1.0f, 0.95f],
            HdrIntensity = 2.6f,
            StretchFactor = 0.06f,
            StretchMinLength = 0.04f,
            RibbonMaxPoints = 48u,
            RibbonMinSegmentDist = 0.08f,
            RibbonTeleportDist = 3.5f,
            RibbonUvTileLength = 1.0f,
            RibbonWidth = 0.32f,
            SoftFadeMeters = 0.0f,
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            trail.SizeOverLifeLut[i] = MathF.Max(0.08f, 1.0f - 0.85f * u);
            trail.ColorOverLifeLut[i * 4 + 3] = MathF.Pow(1.0f - u, 1.3f);
        }
        return new VfxEffectDocument
        {
            Id = "fx.ribbon_trail",
            DisplayName = "Ribbon Trail",
            Seed = 77u,
            BoundsMin = [-8.0f, -2.0f, -8.0f],
            BoundsMax = [8.0f, 6.0f, 8.0f],
            Parameters =
            [
                new VfxParameterModel { Id = "intensity", Type = VfxParameterKind.Float, DefaultValue = [1.0f, 0.0f, 0.0f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
                new VfxParameterModel { Id = "tint", Type = VfxParameterKind.LinearRgb, DefaultValue = [0.35f, 0.85f, 1.0f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
            ],
            Emitters = [trail],
        };
    }

    public static VfxEffectDocument CreateFireworkBurst()
    {
        var shell = new VfxEmitterModel
        {
            Id = "shell",
            DisplayName = "绀艰姳寮?Shell",
            Enabled = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Point,
            RenderMode = VfxRenderKind.StretchedBillboard,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.SparkStreak,
            StartTick = 0u,
            BurstCount = 1u,
            LoopCount = 1u,
            LoopPeriodTicks = 72u,
            Capacity = 4u,
            LocalOffset = [0.0f, 0.1f, 0.0f],
            SpeedMin = 9.0f,
            SpeedMax = 9.0f,
            TiltMinRadians = 1.48f,
            TiltMaxRadians = 1.57f,
            LifeTicksMin = 18u,
            LifeTicksMax = 18u,
            SizeMin = 0.30f,
            SizeMax = 0.30f,
            BaseColorRgba = [1.0f, 0.85f, 0.45f, 1.0f],
            HdrIntensity = 4.2f,
            Gravity = [0.0f, -6.0f, 0.0f],
            Drag = 0.25f,
            StretchFactor = 0.07f,
            StretchMinLength = 0.25f,
            FogInfluence = 0.35f,
            SubEmitters =
            [
                new VfxSubEmitterRuleModel
                {
                    Trigger = VfxSubEmitterTriggerKind.OnDeath,
                    TargetEmitterId = "sub_sparks",
                    SpawnCount = 24u,
                    Probability = 1.0f,
                    InheritVelocity = 0.20f,
                    InheritColor = true,
                },
                new VfxSubEmitterRuleModel
                {
                    Trigger = VfxSubEmitterTriggerKind.OnDeath,
                    TargetEmitterId = "smoke_puff",
                    SpawnCount = 8u,
                    Probability = 1.0f,
                    InheritVelocity = 0.10f,
                    InheritColor = false,
                },
            ],
        };

        var subSparks = new VfxEmitterModel
        {
            Id = "sub_sparks",
            DisplayName = "瀛愮伀鑺?Sub Sparks",
            Enabled = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Sphere,
            RenderMode = VfxRenderKind.StretchedBillboard,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.SparkStreak,
            TriggeredOnly = true,
            BurstCount = 0u,
            Capacity = 128u,
            ShapeRadius = 0.12f,
            SpeedMin = 3.2f,
            SpeedMax = 6.4f,
            TiltMinRadians = -1.2f,
            TiltMaxRadians = 1.2f,
            LifeTicksMin = 22u,
            LifeTicksMax = 30u,
            SizeMin = 0.16f,
            SizeMax = 0.24f,
            BaseColorRgba = [1.0f, 0.65f, 0.28f, 1.0f],
            HdrIntensity = 3.8f,
            Gravity = [0.0f, -9.8f, 0.0f],
            Drag = 1.2f,
            StretchFactor = 0.06f,
            StretchMinLength = 0.14f,
            FogInfluence = 0.50f,
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            subSparks.SizeOverLifeLut[i] = 1.0f - 0.55f * u;
            subSparks.ColorOverLifeLut[i * 4 + 3] = MathF.Pow(1.0f - u, 1.35f);
        }

        var smokePuff = new VfxEmitterModel
        {
            Id = "smoke_puff",
            DisplayName = "鍙楀厜鐑熷洟 Smoke Puff",
            Enabled = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Sphere,
            RenderMode = VfxRenderKind.Billboard,
            BlendMode = VfxBlendKind.PremultipliedAlpha,
            ProceduralShape = VfxProceduralKind.SoftSmokePuff,
            TriggeredOnly = true,
            BurstCount = 0u,
            Capacity = 64u,
            ShapeRadius = 0.25f,
            SpeedMin = 0.4f,
            SpeedMax = 1.2f,
            TiltMinRadians = -1.0f,
            TiltMaxRadians = 1.2f,
            LifeTicksMin = 36u,
            LifeTicksMax = 44u,
            SizeMin = 0.85f,
            SizeMax = 1.35f,
            RotationMaxRadians = 6.2831853f,
            BaseColorRgba = [0.58f, 0.60f, 0.65f, 0.72f],
            HdrIntensity = 1.0f,
            Buoyancy = 0.85f,
            Drag = 1.8f,
            SoftFadeMeters = 0.35f,
            LightingInfluence = 0.85f,
            FogInfluence = 0.90f,
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            smokePuff.SizeOverLifeLut[i] = 0.65f + 1.15f * u;
            smokePuff.ColorOverLifeLut[i * 4 + 3] = MathF.Min(1.0f, u * 5.0f) * MathF.Pow(1.0f - u, 1.5f);
        }

        return new VfxEffectDocument
        {
            Schema = CurrentSchema,
            Id = "fx.firework_burst",
            AssetGuid = "a1f20287-0001-4a2b-8c3d-100000000001",
            DisplayName = "绀艰姳瀛愬彂灏勫櫒 Firework_Burst",
            TickHz = 60u,
            Seed = 108u,
            BoundsMin = [-6.0f, -0.5f, -6.0f],
            BoundsMax = [6.0f, 9.0f, 6.0f],
            Parameters =
            [
                new VfxParameterModel { Id = "intensity", Type = VfxParameterKind.Float, DefaultValue = [1.0f, 0.0f, 0.0f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
                new VfxParameterModel { Id = "tint", Type = VfxParameterKind.LinearRgb, DefaultValue = [1.0f, 0.72f, 0.35f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
            ],
            Emitters = [shell, subSparks, smokePuff],
        };
    }

    public static VfxEffectDocument CreateArcaneVortex()
    {
        var embers = new VfxEmitterModel
        {
            Id = "vortex_embers",
            DisplayName = "鏃嬫丁浣欑儸 Vortex Embers",
            Enabled = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Sphere,
            RenderMode = VfxRenderKind.StretchedBillboard,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.SparkStreak,
            StartTick = 0u,
            BurstCount = 16u,
            RatePerSecond = 45.0f,
            EmitDurationTicks = 60u,
            LoopCount = 0u,
            LoopPeriodTicks = 60u,
            Capacity = 256u,
            LocalOffset = [0.0f, 0.25f, 0.0f],
            ShapeRadius = 1.6f,
            SpeedMin = 0.6f,
            SpeedMax = 1.8f,
            TiltMinRadians = 0.1f,
            TiltMaxRadians = 1.0f,
            LifeTicksMin = 48u,
            LifeTicksMax = 72u,
            SizeMin = 0.09f,
            SizeMax = 0.18f,
            BaseColorRgba = [0.38f, 0.78f, 1.0f, 1.0f],
            HdrIntensity = 3.6f,
            Buoyancy = 1.4f,
            Drag = 0.85f,
            StretchFactor = 0.06f,
            StretchMinLength = 0.12f,
            FogInfluence = 0.35f,
            TurbulenceStrength = 4.2f,
            TurbulenceFrequency = 0.85f,
            TurbulenceScrollSpeed = 0.65f,
            VortexStrength = 9.5f,
            VortexPull = 3.2f,
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            embers.SizeOverLifeLut[i] = 0.7f + 0.5f * MathF.Sin(u * MathF.PI);
            embers.ColorOverLifeLut[i * 4 + 3] = MathF.Min(1.0f, u * 5.0f) * MathF.Pow(1.0f - u, 1.4f);
        }

        var shards = new VfxEmitterModel
        {
            Id = "crystal_shards",
            DisplayName = "鏅剁煶纰庣墖 Crystal Shards",
            Enabled = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Sphere,
            RenderMode = VfxRenderKind.Mesh,
            BlendMode = VfxBlendKind.PremultipliedAlpha,
            ProceduralShape = VfxProceduralKind.Texture,
            StartTick = 0u,
            BurstCount = 8u,
            RatePerSecond = 12.0f,
            EmitDurationTicks = 60u,
            LoopCount = 0u,
            LoopPeriodTicks = 60u,
            Capacity = 96u,
            LocalOffset = [0.0f, 0.4f, 0.0f],
            ShapeRadius = 1.4f,
            SpeedMin = 0.5f,
            SpeedMax = 1.6f,
            TiltMinRadians = 0.15f,
            TiltMaxRadians = 0.9f,
            LifeTicksMin = 60u,
            LifeTicksMax = 84u,
            SizeMin = 0.20f,
            SizeMax = 0.34f,
            RotationMaxRadians = 6.2831853f,
            BaseColorRgba = [0.46f, 0.68f, 1.0f, 0.92f],
            HdrIntensity = 1.8f,
            Buoyancy = 0.9f,
            Drag = 0.6f,
            AngularVelocityMin = -3.8f,
            AngularVelocityMax = 3.8f,
            LightingInfluence = 0.85f,
            FogInfluence = 0.75f,
            TurbulenceStrength = 2.4f,
            TurbulenceFrequency = 0.7f,
            TurbulenceScrollSpeed = 0.5f,
            VortexStrength = 7.0f,
            VortexPull = 2.2f,
            MeshShape = VfxMeshShapeKind.Octahedron,
            MeshScale = [0.65f, 1.35f, 0.65f],
            SpinAxis = [0.0f, 0.0f, 0.0f],
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            shards.SizeOverLifeLut[i] = 0.6f + 0.55f * MathF.Sin(u * MathF.PI);
            shards.ColorOverLifeLut[i * 4 + 3] = MathF.Min(1.0f, u * 6.0f) * MathF.Pow(1.0f - u, 1.2f);
        }

        var rings = new VfxEmitterModel
        {
            Id = "arcane_rings",
            DisplayName = "濂ユ湳鍏夌幆 Arcane Rings",
            Enabled = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Point,
            RenderMode = VfxRenderKind.Mesh,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.Texture,
            StartTick = 0u,
            BurstCount = 2u,
            RatePerSecond = 3.0f,
            EmitDurationTicks = 60u,
            LoopCount = 0u,
            LoopPeriodTicks = 60u,
            Capacity = 32u,
            LocalOffset = [0.0f, 0.35f, 0.0f],
            SpeedMin = 0.25f,
            SpeedMax = 0.55f,
            TiltMinRadians = 1.45f,
            TiltMaxRadians = 1.57f,
            LifeTicksMin = 54u,
            LifeTicksMax = 66u,
            SizeMin = 0.75f,
            SizeMax = 1.05f,
            BaseColorRgba = [0.55f, 0.35f, 1.0f, 0.85f],
            HdrIntensity = 2.8f,
            Buoyancy = 0.75f,
            Drag = 0.45f,
            AngularVelocityMin = 2.4f,
            AngularVelocityMax = 3.6f,
            LightingInfluence = 0.25f,
            FogInfluence = 0.30f,
            MeshShape = VfxMeshShapeKind.Ring,
            MeshScale = [1.8f, 0.35f, 1.8f],
            SpinAxis = [0.0f, 1.0f, 0.0f],
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            rings.SizeOverLifeLut[i] = 0.65f + 0.9f * u;
            rings.ColorOverLifeLut[i * 4 + 3] = MathF.Min(1.0f, u * 5.0f) * MathF.Pow(1.0f - u, 1.35f);
        }

        return new VfxEffectDocument
        {
            Schema = CurrentSchema,
            Id = "fx.arcane_vortex",
            AssetGuid = "a1f20290-0001-4a2b-8c3d-100000000001",
            DisplayName = "濂ユ湳婕╂丁 Arcane_Vortex",
            TickHz = 60u,
            Seed = 204u,
            BoundsMin = [-6.0f, -0.5f, -6.0f],
            BoundsMax = [6.0f, 8.0f, 6.0f],
            Parameters =
            [
                new VfxParameterModel { Id = "intensity", Type = VfxParameterKind.Float, DefaultValue = [1.0f, 0.0f, 0.0f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
                new VfxParameterModel { Id = "tint", Type = VfxParameterKind.LinearRgb, DefaultValue = [0.35f, 0.72f, 1.0f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
            ],
            Emitters = [embers, shards, rings],
        };
    }

    public static VfxEffectDocument CreateDebrisShatter()
    {
        var shards = new VfxEmitterModel
        {
            Id = "rock_shards",
            DisplayName = "纰庡博寮硅烦 Rock Shards",
            Enabled = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Cone,
            RenderMode = VfxRenderKind.Mesh,
            BlendMode = VfxBlendKind.PremultipliedAlpha,
            ProceduralShape = VfxProceduralKind.Texture,
            StartTick = 0u,
            BurstCount = 20u,
            LoopCount = 1u,
            LoopPeriodTicks = 120u,
            Capacity = 64u,
            LocalOffset = [0.0f, 1.4f, 0.0f],
            ShapeRadius = 0.25f,
            ConeAngleRadians = 1.05f,
            SpeedMin = 3.2f,
            SpeedMax = 6.8f,
            TiltMinRadians = 0.35f,
            TiltMaxRadians = 1.15f,
            LifeTicksMin = 75u,
            LifeTicksMax = 105u,
            SizeMin = 0.22f,
            SizeMax = 0.42f,
            RotationMaxRadians = 6.2831853f,
            BaseColorRgba = [0.58f, 0.50f, 0.44f, 1.0f],
            HdrIntensity = 1.0f,
            Gravity = [0.0f, -14.0f, 0.0f],
            Drag = 0.25f,
            AngularVelocityMin = -6.5f,
            AngularVelocityMax = 6.5f,
            LightingInfluence = 0.95f,
            FogInfluence = 0.85f,
            CollisionMode = VfxCollisionKind.Bounce,
            CollisionPlaneY = 0.0f,
            CollisionBounce = 0.48f,
            CollisionFriction = 0.32f,
            CollisionRadius = 0.14f,
            MeshShape = VfxMeshShapeKind.Shard,
            MeshScale = [0.85f, 1.35f, 0.65f],
            SpinAxis = [0.0f, 0.0f, 0.0f],
            SubEmitters =
            [
                new VfxSubEmitterRuleModel
                {
                    Trigger = VfxSubEmitterTriggerKind.OnCollision,
                    TargetEmitterId = "impact_sparks",
                    SpawnCount = 4u,
                    Probability = 1.0f,
                    InheritVelocity = 0.25f,
                    InheritColor = false,
                },
                new VfxSubEmitterRuleModel
                {
                    Trigger = VfxSubEmitterTriggerKind.OnCollision,
                    TargetEmitterId = "impact_dust",
                    SpawnCount = 2u,
                    Probability = 1.0f,
                    InheritVelocity = 0.10f,
                    InheritColor = false,
                },
            ],
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            shards.SizeOverLifeLut[i] = 1.0f - 0.25f * u * u;
            shards.ColorOverLifeLut[i * 4 + 3] = u < 0.85f ? 1.0f : MathF.Max(0.0f, (1.0f - u) / 0.15f);
        }

        var sparks = new VfxEmitterModel
        {
            Id = "impact_sparks",
            DisplayName = "鎾炲嚮鐏姳 Impact Sparks",
            Enabled = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Sphere,
            RenderMode = VfxRenderKind.StretchedBillboard,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.SparkStreak,
            TriggeredOnly = true,
            BurstCount = 0u,
            Capacity = 256u,
            ShapeRadius = 0.06f,
            SpeedMin = 2.0f,
            SpeedMax = 5.5f,
            TiltMinRadians = 0.25f,
            TiltMaxRadians = 1.25f,
            LifeTicksMin = 14u,
            LifeTicksMax = 24u,
            SizeMin = 0.06f,
            SizeMax = 0.12f,
            BaseColorRgba = [1.0f, 0.70f, 0.22f, 1.0f],
            HdrIntensity = 4.2f,
            Gravity = [0.0f, -12.0f, 0.0f],
            Drag = 1.2f,
            StretchFactor = 0.06f,
            StretchMinLength = 0.10f,
            FogInfluence = 0.35f,
            CollisionMode = VfxCollisionKind.Kill,
            CollisionPlaneY = -0.02f,
            CollisionRadius = 0.02f,
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            sparks.SizeOverLifeLut[i] = 1.0f - 0.5f * u;
            sparks.ColorOverLifeLut[i * 4 + 3] = MathF.Pow(1.0f - u, 1.5f);
        }

        var dust = new VfxEmitterModel
        {
            Id = "impact_dust",
            DisplayName = "婧呭皠灏橀浘 Impact Dust",
            Enabled = true,
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Sphere,
            RenderMode = VfxRenderKind.Billboard,
            BlendMode = VfxBlendKind.PremultipliedAlpha,
            ProceduralShape = VfxProceduralKind.SoftSmokePuff,
            TriggeredOnly = true,
            BurstCount = 0u,
            Capacity = 128u,
            ShapeRadius = 0.18f,
            SpeedMin = 0.35f,
            SpeedMax = 1.1f,
            TiltMinRadians = 0.15f,
            TiltMaxRadians = 0.95f,
            LifeTicksMin = 30u,
            LifeTicksMax = 44u,
            SizeMin = 0.55f,
            SizeMax = 0.95f,
            RotationMaxRadians = 6.2831853f,
            BaseColorRgba = [0.62f, 0.58f, 0.52f, 0.65f],
            HdrIntensity = 1.0f,
            Buoyancy = 0.45f,
            Drag = 2.4f,
            SoftFadeMeters = 0.30f,
            LightingInfluence = 0.85f,
            FogInfluence = 0.90f,
            TurbulenceStrength = 1.8f,
            TurbulenceFrequency = 1.2f,
            TurbulenceScrollSpeed = 0.4f,
        };
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            float u = i / (float)(VfxEmitterModel.CurveSampleCount - 1);
            dust.SizeOverLifeLut[i] = 0.55f + 1.25f * u;
            dust.ColorOverLifeLut[i * 4 + 3] = MathF.Min(1.0f, u * 5.0f) * MathF.Pow(1.0f - u, 1.5f);
        }

        return new VfxEffectDocument
        {
            Schema = CurrentSchema,
            Id = "fx.debris_shatter",
            AssetGuid = "a1f20290-0002-4a2b-8c3d-100000000002",
            DisplayName = "纰庡博宕╄ Debris_Shatter",
            TickHz = 60u,
            Seed = 307u,
            BoundsMin = [-6.0f, -0.5f, -6.0f],
            BoundsMax = [6.0f, 6.0f, 6.0f],
            Parameters =
            [
                new VfxParameterModel { Id = "intensity", Type = VfxParameterKind.Float, DefaultValue = [1.0f, 0.0f, 0.0f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
                new VfxParameterModel { Id = "tint", Type = VfxParameterKind.LinearRgb, DefaultValue = [0.92f, 0.68f, 0.48f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
            ],
            Emitters = [shards, sparks, dust],
        };
    }

    public static VfxEffectDocument CreateGpuEmberStorm()
    {
        var embers = new VfxEmitterModel
        {
            Id = "gpu_embers",
            DisplayName = "GPU Embers (4096)",
            Enabled = true,
            AiLocked = false,
            AiEditableFields = ["ratePerSecond", "turbulenceStrength", "vortexStrength", "depthCollisionThickness", "hdrIntensity"],
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Sphere,
            RenderMode = VfxRenderKind.StretchedBillboard,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.SoftRadialGlow,
            SimulationTier = VfxSimulationTierKind.GpuCompute,
            DepthCollisionMode = VfxDepthCollisionKind.Bounce,
            DepthCollisionThickness = 0.45f,
            StartTick = 0u,
            BurstCount = 640u,
            RatePerSecond = 960.0f,
            EmitDurationTicks = 120u,
            LoopCount = 0u,
            LoopPeriodTicks = 120u,
            Capacity = 4096u,
            LocalOffset = [0.0f, 1.8f, 0.0f],
            ShapeRadius = 1.65f,
            ConeAngleRadians = 1.0f,
            SpeedMin = 0.8f,
            SpeedMax = 2.6f,
            TiltMinRadians = -0.35f,
            TiltMaxRadians = 1.05f,
            LifeTicksMin = 65u,
            LifeTicksMax = 120u,
            SizeMin = 0.045f,
            SizeMax = 0.11f,
            RotationMaxRadians = 6.2831853f,
            BaseColorRgba = [1.0f, 0.52f, 0.14f, 0.95f],
            HdrIntensity = 3.4f,
            Gravity = [0.0f, -2.4f, 0.0f],
            Drag = 0.55f,
            AngularVelocityMin = -3.0f,
            AngularVelocityMax = 3.0f,
            StretchFactor = 0.055f,
            StretchMinLength = 0.04f,
            Buoyancy = 0.35f,
            SizeOverLifeLut = [0.45f, 0.85f, 1.0f, 0.98f, 0.94f, 0.89f, 0.84f, 0.78f, 0.72f, 0.65f, 0.58f, 0.50f, 0.42f, 0.33f, 0.22f, 0.08f],
            ColorOverLifeLut =
            [
                1.0f, 0.95f, 0.75f, 0.0f,  1.0f, 0.88f, 0.52f, 1.0f,  1.0f, 0.78f, 0.35f, 1.0f,  1.0f, 0.68f, 0.25f, 0.98f,
                1.0f, 0.60f, 0.18f, 0.95f, 1.0f, 0.52f, 0.14f, 0.90f, 0.96f, 0.45f, 0.12f, 0.84f, 0.92f, 0.38f, 0.10f, 0.76f,
                0.88f, 0.32f, 0.08f, 0.68f, 0.82f, 0.27f, 0.07f, 0.58f, 0.75f, 0.22f, 0.06f, 0.48f, 0.68f, 0.18f, 0.05f, 0.38f,
                0.60f, 0.14f, 0.04f, 0.28f, 0.52f, 0.11f, 0.03f, 0.18f, 0.44f, 0.08f, 0.02f, 0.09f, 0.35f, 0.06f, 0.02f, 0.0f,
            ],
            LightingInfluence = 0.25f,
            FogInfluence = 0.45f,
            TurbulenceStrength = 4.2f,
            TurbulenceFrequency = 0.85f,
            TurbulenceScrollSpeed = 0.75f,
            VortexStrength = 4.8f,
            VortexPull = 0.65f,
            CollisionMode = VfxCollisionKind.Bounce,
            CollisionPlaneY = 0.02f,
            CollisionBounce = 0.52f,
            CollisionFriction = 0.22f,
            CollisionRadius = 0.03f,
        };

        var ash = new VfxEmitterModel
        {
            Id = "ash_haze",
            DisplayName = "Lit Ash Haze (CPU)",
            Enabled = true,
            AiLocked = false,
            AiEditableFields = ["ratePerSecond", "lightingInfluence", "fogInfluence"],
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Sphere,
            RenderMode = VfxRenderKind.Billboard,
            BlendMode = VfxBlendKind.PremultipliedAlpha,
            ProceduralShape = VfxProceduralKind.SoftSmokePuff,
            SimulationTier = VfxSimulationTierKind.CpuDeterministic,
            DepthCollisionMode = VfxDepthCollisionKind.Off,
            DepthCollisionThickness = 0.35f,
            StartTick = 0u,
            BurstCount = 6u,
            RatePerSecond = 14.0f,
            EmitDurationTicks = 120u,
            LoopCount = 0u,
            LoopPeriodTicks = 120u,
            Capacity = 48u,
            LocalOffset = [0.0f, 0.5f, 0.0f],
            ShapeRadius = 0.9f,
            ConeAngleRadians = 0.7f,
            SpeedMin = 0.25f,
            SpeedMax = 0.85f,
            TiltMinRadians = 0.2f,
            TiltMaxRadians = 1.2f,
            LifeTicksMin = 50u,
            LifeTicksMax = 85u,
            SizeMin = 0.55f,
            SizeMax = 1.05f,
            RotationMaxRadians = 6.2831853f,
            BaseColorRgba = [0.46f, 0.42f, 0.38f, 0.42f],
            HdrIntensity = 1.0f,
            Drag = 1.2f,
            AngularVelocityMin = -0.8f,
            AngularVelocityMax = 0.8f,
            StretchFactor = 0.04f,
            StretchMinLength = 0.04f,
            Buoyancy = 0.85f,
            SizeOverLifeLut = [0.55f, 0.72f, 0.86f, 0.98f, 1.08f, 1.16f, 1.24f, 1.30f, 1.36f, 1.42f, 1.47f, 1.52f, 1.56f, 1.60f, 1.63f, 1.65f],
            ColorOverLifeLut =
            [
                1.0f, 1.0f, 1.0f, 0.0f,  1.0f, 1.0f, 1.0f, 0.48f, 1.0f, 1.0f, 1.0f, 0.82f, 1.0f, 1.0f, 1.0f, 0.95f,
                1.0f, 1.0f, 1.0f, 0.92f, 1.0f, 1.0f, 1.0f, 0.86f, 1.0f, 1.0f, 1.0f, 0.78f, 1.0f, 1.0f, 1.0f, 0.69f,
                1.0f, 1.0f, 1.0f, 0.59f, 1.0f, 1.0f, 1.0f, 0.49f, 1.0f, 1.0f, 1.0f, 0.39f, 1.0f, 1.0f, 1.0f, 0.30f,
                1.0f, 1.0f, 1.0f, 0.21f, 1.0f, 1.0f, 1.0f, 0.13f, 1.0f, 1.0f, 1.0f, 0.06f, 1.0f, 1.0f, 1.0f, 0.0f,
            ],
            IntensityParamWeight = 0.6f,
            TintParamWeight = 0.35f,
            SoftFadeMeters = 0.35f,
            LightingInfluence = 0.95f,
            FogInfluence = 0.85f,
            TurbulenceStrength = 1.6f,
            TurbulenceFrequency = 0.9f,
            TurbulenceScrollSpeed = 0.4f,
            VortexStrength = 2.2f,
            VortexPull = 0.35f,
        };

        return new VfxEffectDocument
        {
            Schema = CurrentSchema,
            Id = "fx.gpu_ember_storm",
            AssetGuid = "a1f20291-0001-4a2b-8c3d-100000000001",
            DisplayName = "GPU Ember Storm (Compute + Depth Collision)",
            TickHz = 60u,
            Seed = 509u,
            BoundsMin = [-6.0f, -0.5f, -6.0f],
            BoundsMax = [6.0f, 6.5f, 6.0f],
            Parameters =
            [
                new VfxParameterModel { Id = "intensity", Type = VfxParameterKind.Float, DefaultValue = [1.0f, 0.0f, 0.0f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
                new VfxParameterModel { Id = "tint", Type = VfxParameterKind.LinearRgb, DefaultValue = [1.0f, 0.56f, 0.18f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
            ],
            Emitters = [embers, ash],
        };
    }

    public static VfxEffectDocument CreateCustomMeshBarrage()
    {
        var orbs = new VfxEmitterModel
        {
            Id = "dimpled_orbs",
            DisplayName = "Custom Dimpled Orbs",
            Enabled = true,
            AiLocked = false,
            AiEditableFields = ["burstCount", "collisionBounce", "lightingInfluence", "hdrIntensity"],
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Cone,
            RenderMode = VfxRenderKind.Mesh,
            BlendMode = VfxBlendKind.PremultipliedAlpha,
            ProceduralShape = VfxProceduralKind.Texture,
            SimulationTier = VfxSimulationTierKind.CpuDeterministic,
            DepthCollisionMode = VfxDepthCollisionKind.Off,
            DepthCollisionThickness = 0.35f,
            CustomMeshAssetGuid = "2a7871dd-c3f2-4561-8d94-2a5d4982bc06",
            StartTick = 0u,
            BurstCount = 16u,
            EmitDurationTicks = 10u,
            LoopCount = 1u,
            LoopPeriodTicks = 120u,
            Capacity = 32u,
            LocalOffset = [0.0f, 1.4f, 0.0f],
            ShapeRadius = 0.25f,
            ConeAngleRadians = 0.85f,
            SpeedMin = 2.4f,
            SpeedMax = 4.8f,
            TiltMinRadians = 0.25f,
            TiltMaxRadians = 1.15f,
            LifeTicksMin = 80u,
            LifeTicksMax = 110u,
            SizeMin = 0.16f,
            SizeMax = 0.28f,
            RotationMaxRadians = 6.2831853f,
            BaseColorRgba = [0.92f, 0.78f, 0.56f, 1.0f],
            HdrIntensity = 1.35f,
            Gravity = [0.0f, -9.8f, 0.0f],
            Drag = 0.15f,
            AngularVelocityMin = -6.0f,
            AngularVelocityMax = 6.0f,
            StretchFactor = 0.0f,
            StretchMinLength = 0.04f,
            SizeOverLifeLut = [0.65f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 0.95f, 0.85f, 0.65f, 0.40f, 0.12f],
            ColorOverLifeLut =
            [
                1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f,
                1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f,
                1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 0.95f,
                1.0f, 1.0f, 1.0f, 0.82f, 1.0f, 1.0f, 1.0f, 0.55f, 1.0f, 1.0f, 1.0f, 0.25f, 1.0f, 1.0f, 1.0f, 0.0f,
            ],
            LightingInfluence = 1.0f,
            FogInfluence = 0.65f,
            TurbulenceStrength = 0.35f,
            TurbulenceFrequency = 1.1f,
            TurbulenceScrollSpeed = 0.3f,
            CollisionMode = VfxCollisionKind.Bounce,
            CollisionPlaneY = 0.02f,
            CollisionBounce = 0.58f,
            CollisionFriction = 0.2f,
            CollisionRadius = 0.14f,
            MeshShape = VfxMeshShapeKind.Octahedron,
            MeshScale = [1.0f, 1.0f, 1.0f],
            SpinAxis = [0.0f, 0.0f, 0.0f],
            SubEmitters =
            [
                new VfxSubEmitterRuleModel
                {
                    Trigger = VfxSubEmitterTriggerKind.OnCollision,
                    TargetEmitterId = "bounce_glints",
                    SpawnCount = 4u,
                    Probability = 1.0f,
                    InheritVelocity = 0.25f,
                    InheritColor = false,
                },
            ],
        };

        var glints = new VfxEmitterModel
        {
            Id = "bounce_glints",
            DisplayName = "Bounce Glint Sparks",
            Enabled = true,
            AiLocked = false,
            AiEditableFields = ["hdrIntensity", "sizeMax"],
            Space = VfxSpace.World,
            EmitShape = VfxShapeKind.Sphere,
            RenderMode = VfxRenderKind.StretchedBillboard,
            BlendMode = VfxBlendKind.Additive,
            ProceduralShape = VfxProceduralKind.SparkStreak,
            TriggeredOnly = true,
            BurstCount = 0u,
            LoopCount = 1u,
            LoopPeriodTicks = 60u,
            Capacity = 256u,
            LocalOffset = [0.0f, 0.02f, 0.0f],
            ShapeRadius = 0.05f,
            ConeAngleRadians = 0.7f,
            SpeedMin = 1.6f,
            SpeedMax = 4.2f,
            TiltMinRadians = 0.25f,
            TiltMaxRadians = 1.25f,
            LifeTicksMin = 10u,
            LifeTicksMax = 22u,
            SizeMin = 0.04f,
            SizeMax = 0.08f,
            BaseColorRgba = [1.0f, 0.78f, 0.32f, 1.0f],
            HdrIntensity = 3.8f,
            Gravity = [0.0f, -8.5f, 0.0f],
            Drag = 1.4f,
            StretchFactor = 0.055f,
            StretchMinLength = 0.09f,
            SizeOverLifeLut = [1.0f, 0.96f, 0.92f, 0.88f, 0.84f, 0.80f, 0.76f, 0.72f, 0.68f, 0.64f, 0.60f, 0.56f, 0.52f, 0.48f, 0.44f, 0.40f],
            ColorOverLifeLut =
            [
                1.0f, 1.0f, 1.0f, 1.0f,  1.0f, 1.0f, 1.0f, 0.90f, 1.0f, 1.0f, 1.0f, 0.80f, 1.0f, 1.0f, 1.0f, 0.70f,
                1.0f, 1.0f, 1.0f, 0.60f, 1.0f, 1.0f, 1.0f, 0.51f, 1.0f, 1.0f, 1.0f, 0.43f, 1.0f, 1.0f, 1.0f, 0.35f,
                1.0f, 1.0f, 1.0f, 0.28f, 1.0f, 1.0f, 1.0f, 0.22f, 1.0f, 1.0f, 1.0f, 0.16f, 1.0f, 1.0f, 1.0f, 0.11f,
                1.0f, 1.0f, 1.0f, 0.07f, 1.0f, 1.0f, 1.0f, 0.04f, 1.0f, 1.0f, 1.0f, 0.01f, 1.0f, 1.0f, 1.0f, 0.0f,
            ],
            TintParamWeight = 0.75f,
            FogInfluence = 0.35f,
            CollisionMode = VfxCollisionKind.Kill,
            CollisionPlaneY = -0.02f,
            CollisionRadius = 0.02f,
        };

        return new VfxEffectDocument
        {
            Schema = CurrentSchema,
            Id = "fx.custom_mesh_barrage",
            AssetGuid = "a1f20291-0002-4a2b-8c3d-100000000002",
            DisplayName = "Custom StaticMesh Barrage (Lit Dimpled Spheres)",
            TickHz = 60u,
            Seed = 612u,
            BoundsMin = [-6.0f, -0.5f, -6.0f],
            BoundsMax = [6.0f, 6.0f, 6.0f],
            Parameters =
            [
                new VfxParameterModel { Id = "intensity", Type = VfxParameterKind.Float, DefaultValue = [1.0f, 0.0f, 0.0f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
                new VfxParameterModel { Id = "tint", Type = VfxParameterKind.LinearRgb, DefaultValue = [0.95f, 0.82f, 0.62f, 1.0f], MinValue = 0.0f, MaxValue = 4.0f },
            ],
            Emitters = [orbs, glints],
        };
    }

    public static VfxEffectDocument CreateFromTemplate(string templateName, string? idOverride = null)
    {
        VfxEffectDocument doc = templateName.ToLowerInvariant() switch
        {
            "impact" or "impact_metal" => CreateImpactMetal(),
            "muzzle" or "muzzle_flash" => CreateMuzzleFlash(),
            "smoke" or "smoke_column" or "smoke_loop" => CreateSmokeColumn(),
            "fire" or "fire_loop" => CreateFireLoop(),
            "ribbon" or "ribbon_trail" => CreateRibbonTrail(),
            "firework" or "firework_burst" => CreateFireworkBurst(),
            "vortex" or "arcane_vortex" => CreateArcaneVortex(),
            "debris" or "debris_shatter" => CreateDebrisShatter(),
            "gpu_ember_storm" or "ember_storm" => CreateGpuEmberStorm(),
            "custom_mesh_barrage" or "mesh_barrage" => CreateCustomMeshBarrage(),
            "blank" => CreateBlank(),
            _ => throw new ArgumentException($"Unknown VFX template '{templateName}'. Supported: impact_metal, muzzle_flash, smoke_column, fire_loop, ribbon_trail, firework_burst, arcane_vortex, debris_shatter, gpu_ember_storm, custom_mesh_barrage, blank."),
        };
        if (!string.IsNullOrWhiteSpace(idOverride)) doc.Id = idOverride;
        return doc;
    }
}

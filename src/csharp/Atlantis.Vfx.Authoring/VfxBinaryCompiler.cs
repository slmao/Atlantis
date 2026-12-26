using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Atlantis.Vfx.Authoring;

public enum VfxDiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

// Structured diagnostic matching Plan Section 6.3 (code, severity, documentId, emitterId, moduleId, field, tick, actual, limit, hint, fixOps).
public sealed record VfxDiagnostic(
    string Code,
    VfxDiagnosticSeverity Severity,
    string DocumentId,
    string? EmitterId,
    string? ModuleId,
    string? Field,
    int? Tick,
    double? Actual,
    double? Limit,
    string Message,
    string? Hint = null,
    IReadOnlyList<VfxEditOp>? FixOps = null);

public sealed record VfxCompileResult(
    bool IsOk,
    byte[]? AvfxBytes,
    string? SemanticHash,
    IReadOnlyList<VfxDiagnostic> Diagnostics);

// Validates VfxEffectDocument and emits byte-exact little-endian .avfx v5 artifacts matching C++ asset_system::decodeVfxArtifact (Spec 0287-0291).
public static class VfxBinaryCompiler
{
    public const uint AvfxSchemaVersion = 5u;
    public const uint MaxParameters = 64u;
    public const uint MaxEmitters = 32u;
    public const uint MaxEmitterCapacity = 65536u;
    public const uint MaxTickHz = 240u;
    public const uint MaxRibbonPoints = 256u;
    public const uint MaxSubEmittersPerEmitter = 4u;
    public const uint MaxSubEmitterSpawnCount = 32u;
    public const uint MaxSubEmitterDepth = 2u;

    // Parses canonical lowercase 8-4-4-4-12 GUID text into 16 big-endian/text-order bytes matching C++ asset_system::parseAssetGuid.
    public static bool TryParseCanonicalGuidBytes(string? guidText, out byte[] bytes16)
    {
        bytes16 = new byte[16];
        if (string.IsNullOrEmpty(guidText)) return true;
        if (guidText.Length != 36) return false;
        if (guidText[8] != '-' || guidText[13] != '-' || guidText[18] != '-' || guidText[23] != '-') return false;

        int dst = 0;
        int pos = 0;
        while (pos < 36)
        {
            if (pos is 8 or 13 or 18 or 23)
            {
                pos++;
                continue;
            }
            int hi = ParseLowerHex(guidText[pos]);
            int lo = ParseLowerHex(guidText[pos + 1]);
            if (hi < 0 || lo < 0) return false;
            bytes16[dst++] = (byte)((hi << 4) | lo);
            pos += 2;
        }
        return dst == 16;
    }

    private static int ParseLowerHex(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => 10 + (c - 'a'),
        _ => -1,
    };

    public static int ResolveSubEmitterTargetIndex(VfxEffectDocument doc, VfxSubEmitterRuleModel rule)
    {
        if (!string.IsNullOrEmpty(rule.TargetEmitterId))
        {
            for (int i = 0; i < doc.Emitters.Count; ++i)
            {
                if (string.Equals(doc.Emitters[i].Id, rule.TargetEmitterId, StringComparison.Ordinal))
                    return i;
            }
            return -1;
        }
        if (rule.TargetEmitterIndex.HasValue && rule.TargetEmitterIndex.Value < (uint)doc.Emitters.Count)
        {
            return (int)rule.TargetEmitterIndex.Value;
        }
        return -1;
    }

    public static bool IsValidIdentifier(string? s, int maxLen)
    {
        if (string.IsNullOrEmpty(s) || s.Length > maxLen) return false;
        foreach (char c in s)
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                      c is '.' or '_' or '-';
            if (!ok) return false;
        }
        return true;
    }

    public static IReadOnlyList<VfxDiagnostic> Validate(VfxEffectDocument doc, uint? mobileParticleTickBudget = null)
    {
        var diags = new List<VfxDiagnostic>();
        if (doc.IsReadOnly)
        {
            diags.Add(new("UnknownSchemaReadOnly", VfxDiagnosticSeverity.Error, doc.Id, null, null, "schema", null, null, null,
                doc.ReadOnlyReason ?? "Document is read-only due to unsupported schema version.",
                "Upgrade Atlantis or convert the document to atlantis.vfx/1."));
        }
        if (!IsValidIdentifier(doc.Id, 128))
        {
            diags.Add(new("InvalidDocumentId", VfxDiagnosticSeverity.Error, doc.Id, null, null, "id", null, null, null,
                $"Invalid document ID '{doc.Id}'.", "Use 1..128 ASCII letters, digits, '.', '_', or '-'."));
        }
        // Spec 0302 R4 / ADR 0337 D3: V1 locks tickHz strictly to 60 Hz across C++/C#/GPU shader parity.
        if (doc.TickHz != 60u)
        {
            diags.Add(new("InvalidTickHz", VfxDiagnosticSeverity.Error, doc.Id, null, null, "tickHz", null, doc.TickHz, 60u,
                $"V1 requires tickHz == 60 (got {doc.TickHz}).", "Set tickHz to 60."));
        }
        if (doc.BoundsMin.Length != 3 || doc.BoundsMax.Length != 3 ||
            doc.BoundsMin.Any(v => !float.IsFinite(v)) || doc.BoundsMax.Any(v => !float.IsFinite(v)) ||
            doc.BoundsMin[0] > doc.BoundsMax[0] || doc.BoundsMin[1] > doc.BoundsMax[1] || doc.BoundsMin[2] > doc.BoundsMax[2])
        {
            diags.Add(new("InvalidBounds", VfxDiagnosticSeverity.Error, doc.Id, null, null, "bounds", null, null, null,
                "Conservative bounds must contain 3 finite floats with min <= max."));
        }
        if (doc.Parameters.Count > MaxParameters)
        {
            diags.Add(new("TooManyParameters", VfxDiagnosticSeverity.Error, doc.Id, null, null, "parameters", null, doc.Parameters.Count, MaxParameters,
                $"Parameter count {doc.Parameters.Count} exceeds maximum {MaxParameters}."));
        }
        var seenParams = new HashSet<string>(StringComparer.Ordinal);
        foreach (VfxParameterModel p in doc.Parameters)
        {
            if (!IsValidIdentifier(p.Id, 64) || !seenParams.Add(p.Id))
            {
                diags.Add(new("InvalidParameter", VfxDiagnosticSeverity.Error, doc.Id, null, null, p.Id, null, null, null,
                    $"Parameter ID '{p.Id}' is invalid or duplicated."));
            }
            if (!float.IsFinite(p.MinValue) || !float.IsFinite(p.MaxValue) || p.MinValue > p.MaxValue ||
                p.DefaultValue.Length != 4 || p.DefaultValue.Any(v => !float.IsFinite(v)))
            {
                diags.Add(new("InvalidParameterRange", VfxDiagnosticSeverity.Error, doc.Id, null, null, p.Id, null, null, null,
                    $"Parameter '{p.Id}' has non-finite defaults or min > max."));
            }
        }
        if (doc.Emitters.Count == 0 || doc.Emitters.Count > MaxEmitters)
        {
            diags.Add(new("InvalidEmitterCount", VfxDiagnosticSeverity.Error, doc.Id, null, null, "emitters", null, doc.Emitters.Count, MaxEmitters,
                $"Emitter count must be in 1..{MaxEmitters}."));
        }

        var seenEmitters = new HashSet<string>(StringComparer.Ordinal);
        foreach (VfxEmitterModel e in doc.Emitters)
        {
            if (!IsValidIdentifier(e.Id, 64) || !seenEmitters.Add(e.Id))
            {
                diags.Add(new("DuplicateOrInvalidEmitterId", VfxDiagnosticSeverity.Error, doc.Id, e.Id, null, "id", null, null, null,
                    $"Emitter ID '{e.Id}' is invalid or duplicated."));
            }
            if (e.Capacity == 0u || e.Capacity > MaxEmitterCapacity)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "spawn.burst", "capacity", null, e.Capacity, MaxEmitterCapacity,
                    $"Emitter '{e.Id}' capacity must be in 1..{MaxEmitterCapacity}."));
            }
            if (e.BurstCount > MaxEmitterCapacity)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "spawn.burst", "count", null, e.BurstCount, MaxEmitterCapacity,
                    $"Emitter '{e.Id}' burstCount exceeds {MaxEmitterCapacity}."));
            }
            if (e.LifeTicksMin == 0u || e.LifeTicksMax < e.LifeTicksMin)
            {
                diags.Add(new("InvalidLifetime", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "init.lifetime_size", "lifeTicks", null, e.LifeTicksMin, 1,
                    $"Emitter '{e.Id}' requires lifeTicksMin >= 1 and lifeTicksMax >= lifeTicksMin."));
            }
            if (!float.IsFinite(e.RatePerSecond) || e.RatePerSecond < 0.0f)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "spawn.rate", "ratePerSecond", null, e.RatePerSecond, 0,
                    $"Emitter '{e.Id}' ratePerSecond must be finite and >= 0."));
            }
            if (e.LoopCount != 1u && e.LoopPeriodTicks == 0u)
            {
                diags.Add(new("InvalidLoopPeriod", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "spawn.rate", "loopPeriodTicks", null, e.LoopPeriodTicks, 1,
                    $"Emitter '{e.Id}' requires loopPeriodTicks >= 1 when looping."));
            }
            if (!float.IsFinite(e.SizeMin) || !float.IsFinite(e.SizeMax) || e.SizeMin <= 0.0f || e.SizeMax < e.SizeMin)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "init.lifetime_size", "sizeMin", null, e.SizeMin, 0.001,
                    $"Emitter '{e.Id}' size must be strictly positive with sizeMax >= sizeMin."));
            }
            if (!float.IsFinite(e.SpeedMin) || !float.IsFinite(e.SpeedMax) || e.SpeedMin < 0.0f || e.SpeedMax < e.SpeedMin)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "init.shape_velocity", "speedMin", null, e.SpeedMin, 0,
                    $"Emitter '{e.Id}' speed must be finite and >= 0 with speedMax >= speedMin."));
            }
            if (!float.IsFinite(e.Drag) || e.Drag < 0.0f || !float.IsFinite(e.HdrIntensity) || e.HdrIntensity < 0.0f ||
                !float.IsFinite(e.ShapeRadius) || e.ShapeRadius < 0.0f ||
                !float.IsFinite(e.ConeAngleRadians) || e.ConeAngleRadians < 0.0f || e.ConeAngleRadians > 3.1415927f ||
                !float.IsFinite(e.StretchFactor) || e.StretchFactor < 0.0f ||
                !float.IsFinite(e.StretchMinLength) || e.StretchMinLength < 0.0f ||
                !float.IsFinite(e.FlipbookFps) || e.FlipbookFps < 0.0f || !float.IsFinite(e.Buoyancy))
            {
                diags.Add(new("InvalidValue", VfxDiagnosticSeverity.Error, doc.Id, e.Id, null, null, null, null, null,
                    $"Emitter '{e.Id}' contains non-finite or negative scalar parameters."));
            }
            if (e.FlipbookCols == 0 || e.FlipbookCols > 32 || e.FlipbookRows == 0 || e.FlipbookRows > 32)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.sprite", "flipbookCols", null, e.FlipbookCols, 32,
                    $"Emitter '{e.Id}' flipbook grid dimensions must be in 1..32."));
            }
            if (e.TextureSlotIndex > VfxTextureCodec.MaxPackageTextureSlots)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.sprite", "textureSlotIndex", null,
                    e.TextureSlotIndex, VfxTextureCodec.MaxPackageTextureSlots,
                    $"Emitter '{e.Id}' textureSlotIndex ({e.TextureSlotIndex}) exceeds maximum logical slot {VfxTextureCodec.MaxPackageTextureSlots}."));
            }
            bool hasTexPath = !string.IsNullOrWhiteSpace(e.TextureAssetPath);
            bool hasTexGuid = !string.IsNullOrWhiteSpace(e.TextureAssetGuid);
            if (hasTexPath && hasTexGuid)
            {
                diags.Add(new("AmbiguousTextureBinding", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.sprite", "textureAssetPath", null, null, null,
                    $"Emitter '{e.Id}' sets both textureAssetPath and textureAssetGuid; specify only one texture binding.",
                    "Clear either textureAssetPath or textureAssetGuid."));
            }
            if (hasTexPath)
            {
                string normTexPath = e.TextureAssetPath!.Trim();
                if (!VfxPackageBuilder.IsSafeRelativePath(normTexPath) || !VfxTextureCodec.IsSupportedTextureFileName(normTexPath))
                {
                    diags.Add(new("InvalidTextureAssetPath", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.sprite", "textureAssetPath", null, null, null,
                        $"Emitter '{e.Id}' textureAssetPath '{e.TextureAssetPath}' must be a safe forward-slash relative '.png' or '.atex' path.",
                        "Use a project-relative path such as 'assets/vfx/textures/spark_atlas.png'."));
                }
            }
            if (hasTexGuid)
            {
                string normTexGuid = e.TextureAssetGuid!.Trim();
                if (!TryParseCanonicalGuidBytes(normTexGuid, out byte[] texGuidBytes) || !texGuidBytes.Any(static b => b != 0))
                {
                    diags.Add(new("InvalidTextureAssetGuid", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.sprite", "textureAssetGuid", null, null, null,
                        $"Emitter '{e.Id}' textureAssetGuid '{e.TextureAssetGuid}' must be a non-zero canonical lowercase 8-4-4-4-12 GUID."));
                }
            }
            if ((hasTexPath || hasTexGuid) && e.ProceduralShape != VfxProceduralKind.Texture)
            {
                diags.Add(new("TextureWithProceduralMask", VfxDiagnosticSeverity.Warning, doc.Id, e.Id, "output.sprite", "proceduralShape", null, null, null,
                    $"Emitter '{e.Id}' binds a project texture while proceduralShape is '{e.ProceduralShape}'; shader output multiplies texture by procedural mask.",
                    "Set proceduralShape to Texture (0) unless additional procedural radial/smoke masking is intentional."));
            }
            if (e.LocalOffset.Length != 3 || e.LocalOffset.Any(v => !float.IsFinite(v)) ||
                e.Gravity.Length != 3 || e.Gravity.Any(v => !float.IsFinite(v)) ||
                e.BaseColorRgba.Length != 4 || e.BaseColorRgba.Any(v => !float.IsFinite(v) || v < 0.0f) || e.BaseColorRgba[3] > 1.0f ||
                e.SizeOverLifeLut.Length != VfxEmitterModel.CurveSampleCount || e.SizeOverLifeLut.Any(v => !float.IsFinite(v) || v < 0.0f) ||
                e.ColorOverLifeLut.Length != VfxEmitterModel.CurveSampleCount * 4 || e.ColorOverLifeLut.Any(v => !float.IsFinite(v) || v < 0.0f))
            {
                diags.Add(new("InvalidArrayOrCurve", VfxDiagnosticSeverity.Error, doc.Id, e.Id, null, null, null, null, null,
                    $"Emitter '{e.Id}' contains malformed vector, color, or LUT curve data."));
            }
            if (!float.IsFinite(e.SoftFadeMeters) || e.SoftFadeMeters < 0.0f)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.sprite", "softFadeMeters", null, e.SoftFadeMeters, 0,
                    $"Emitter '{e.Id}' softFadeMeters must be finite and >= 0."));
            }
            if (e.RibbonMaxPoints < 2u || e.RibbonMaxPoints > MaxRibbonPoints)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.ribbon", "ribbonMaxPoints", null, e.RibbonMaxPoints, MaxRibbonPoints,
                    $"Emitter '{e.Id}' ribbonMaxPoints must be in 2..{MaxRibbonPoints}."));
            }
            if (!float.IsFinite(e.RibbonMinSegmentDist) || e.RibbonMinSegmentDist < 0.0f ||
                !float.IsFinite(e.RibbonTeleportDist) || e.RibbonTeleportDist < 0.0f ||
                !float.IsFinite(e.RibbonUvTileLength) || e.RibbonUvTileLength <= 0.0f ||
                !float.IsFinite(e.RibbonWidth) || e.RibbonWidth <= 0.0f)
            {
                diags.Add(new("InvalidValue", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.ribbon", "ribbonWidth", null, null, null,
                    $"Emitter '{e.Id}' ribbon parameters must be finite with positive width and UV tile length."));
            }
            if (!float.IsFinite(e.LightingInfluence) || e.LightingInfluence < 0.0f || e.LightingInfluence > 1.0f)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.sprite", "lightingInfluence", null, e.LightingInfluence, 1.0,
                    $"Emitter '{e.Id}' lightingInfluence must be in [0, 1]."));
            }
            if (!float.IsFinite(e.FogInfluence) || e.FogInfluence < 0.0f || e.FogInfluence > 1.0f)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.sprite", "fogInfluence", null, e.FogInfluence, 1.0,
                    $"Emitter '{e.Id}' fogInfluence must be in [0, 1]."));
            }
            if (e.SubEmitters.Count > MaxSubEmittersPerEmitter)
            {
                diags.Add(new("TooManySubEmitters", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "spawn.burst", "subEmitters", null, e.SubEmitters.Count, MaxSubEmittersPerEmitter,
                    $"Emitter '{e.Id}' has {e.SubEmitters.Count} sub-emitter rules; maximum is {MaxSubEmittersPerEmitter}."));
            }
            bool validCustomMeshGuid = TryParseCanonicalGuidBytes(e.CustomMeshAssetGuid, out byte[] customMeshBytes);
            bool hasCustomMeshGuid = validCustomMeshGuid && customMeshBytes.Any(static b => b != 0);
            if (!validCustomMeshGuid)
            {
                diags.Add(new("InvalidCustomMeshGuid", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.mesh", "customMeshAssetGuid", null, null, null,
                    $"Emitter '{e.Id}' customMeshAssetGuid '{e.CustomMeshAssetGuid}' must be a canonical lowercase 8-4-4-4-12 GUID."));
            }
            if (e.RenderMode == VfxRenderKind.Mesh && e.MeshShape == VfxMeshShapeKind.None && !hasCustomMeshGuid)
            {
                diags.Add(new("InvalidMeshShape", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.mesh", "meshShape", null, null, null,
                    $"Emitter '{e.Id}' uses Mesh renderMode and requires a non-None meshShape or customMeshAssetGuid."));
            }
            if (hasCustomMeshGuid && e.RenderMode != VfxRenderKind.Mesh)
            {
                diags.Add(new("InvalidCustomMeshRenderMode", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.mesh", "customMeshAssetGuid", null, null, null,
                    $"Emitter '{e.Id}' sets customMeshAssetGuid but renderMode is '{e.RenderMode}' instead of Mesh."));
            }
            if (!float.IsFinite(e.DepthCollisionThickness) || e.DepthCollisionThickness < 0.01f || e.DepthCollisionThickness > 10.0f)
            {
                diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "update.forces", "depthCollisionThickness", null, e.DepthCollisionThickness, 10.0,
                    $"Emitter '{e.Id}' depthCollisionThickness must be in [0.01, 10.0] meters."));
            }
            if (e.SimulationTier == VfxSimulationTierKind.GpuCompute &&
                ((e.RenderMode != VfxRenderKind.Billboard && e.RenderMode != VfxRenderKind.StretchedBillboard) ||
                 e.SubEmitters.Count > 0 || e.TriggeredOnly))
            {
                diags.Add(new("InvalidGpuComputeEmitter", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "output.sprite", "simulationTier", null, null, null,
                    $"Emitter '{e.Id}' uses GpuCompute tier which requires Billboard/StretchedBillboard, no subEmitters, and triggeredOnly == false."));
            }
            if (!float.IsFinite(e.TurbulenceStrength) || e.TurbulenceStrength < 0.0f ||
                !float.IsFinite(e.TurbulenceFrequency) || e.TurbulenceFrequency <= 0.0f ||
                !float.IsFinite(e.TurbulenceScrollSpeed) || e.TurbulenceScrollSpeed < 0.0f ||
                !float.IsFinite(e.VortexStrength) || !float.IsFinite(e.VortexPull) ||
                !float.IsFinite(e.CollisionPlaneY) ||
                !float.IsFinite(e.CollisionBounce) || e.CollisionBounce < 0.0f || e.CollisionBounce > 1.0f ||
                !float.IsFinite(e.CollisionFriction) || e.CollisionFriction < 0.0f || e.CollisionFriction > 1.0f ||
                !float.IsFinite(e.CollisionRadius) || e.CollisionRadius < 0.0f ||
                e.MeshScale.Length != 3 || e.MeshScale.Any(v => !float.IsFinite(v) || v <= 0.0f) ||
                e.SpinAxis.Length != 3 || e.SpinAxis.Any(v => !float.IsFinite(v)))
            {
                diags.Add(new("InvalidValue", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "update.forces", "turbulenceStrength", null, null, null,
                    $"Emitter '{e.Id}' contains invalid F4 force, collision, or mesh scale/spinAxis values."));
            }
            if (e.BurstCount > e.Capacity)
            {
                diags.Add(new("BurstExceedsCapacity", VfxDiagnosticSeverity.Warning, doc.Id, e.Id, "spawn.burst", "count", 0, e.BurstCount, e.Capacity,
                    $"Emitter '{e.Id}' burstCount ({e.BurstCount}) exceeds capacity ({e.Capacity}); excess births will be rejected.",
                    "Increase capacity or reduce burstCount."));
            }
            if (mobileParticleTickBudget.HasValue && e.BlendMode == VfxBlendKind.PremultipliedAlpha)
            {
                ulong estimatedTicks = (ulong)e.BurstCount * e.LifeTicksMax;
                if (estimatedTicks > mobileParticleTickBudget.Value)
                {
                    uint suggestedCount = Math.Max(1u, e.BurstCount / 2u);
                    uint suggestedLife = Math.Max(1u, e.LifeTicksMax * 2u / 3u);
                    diags.Add(new("OverBudget", VfxDiagnosticSeverity.Warning, doc.Id, e.Id, "spawn.burst", "count", 0,
                        estimatedTicks, mobileParticleTickBudget.Value,
                        $"Blend emitter '{e.Id}' estimated particle-ticks ({estimatedTicks}) exceeds mobile budget ({mobileParticleTickBudget.Value}).",
                        $"Reduce '{e.Id}' count to {suggestedCount} and lifeTicks to {suggestedLife}.",
                        [
                            new("set", e.Id, "count", suggestedCount),
                            new("set", e.Id, "lifeTicks", suggestedLife),
                        ]));
                }
            }
        }

        // Spec 0289 R1 / ADR 0326 D1: validate sub-emitter targets, ranges, acyclicity, and maxDepth <= 2.
        int emitterCount = doc.Emitters.Count;
        var adjacency = new List<int>[emitterCount];
        for (int i = 0; i < emitterCount; ++i)
        {
            adjacency[i] = [];
            VfxEmitterModel e = doc.Emitters[i];
            foreach (VfxSubEmitterRuleModel rule in e.SubEmitters)
            {
                if (rule.Trigger != VfxSubEmitterTriggerKind.OnBirth &&
                    rule.Trigger != VfxSubEmitterTriggerKind.OnDeath &&
                    rule.Trigger != VfxSubEmitterTriggerKind.OnCollision)
                {
                    diags.Add(new("InvalidSubEmitterTrigger", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "spawn.burst", "subEmitters", null, null, null,
                        $"Emitter '{e.Id}' sub-emitter rule must use OnBirth, OnDeath, or OnCollision trigger."));
                    continue;
                }
                int tgt = ResolveSubEmitterTargetIndex(doc, rule);
                if (tgt < 0 || tgt >= emitterCount || tgt == i)
                {
                    diags.Add(new("InvalidSubEmitterTarget", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "spawn.burst", "subEmitters", null, null, null,
                        $"Emitter '{e.Id}' sub-emitter target '{rule.TargetEmitterId ?? rule.TargetEmitterIndex?.ToString()}' is missing or self-referential."));
                    continue;
                }
                if (doc.Emitters[tgt].RenderMode == VfxRenderKind.Ribbon)
                {
                    diags.Add(new("InvalidSubEmitterTarget", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "spawn.burst", "subEmitters", null, null, null,
                        $"Emitter '{e.Id}' cannot trigger Ribbon emitter '{doc.Emitters[tgt].Id}'."));
                }
                if (doc.Emitters[tgt].SimulationTier == VfxSimulationTierKind.GpuCompute)
                {
                    diags.Add(new("InvalidSubEmitterTarget", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "spawn.burst", "subEmitters", null, null, null,
                        $"Emitter '{e.Id}' cannot trigger GpuCompute emitter '{doc.Emitters[tgt].Id}' in V1.",
                        "Set target emitter simulationTier to cpuDeterministic."));
                }
                if (rule.SpawnCount == 0u || rule.SpawnCount > MaxSubEmitterSpawnCount)
                {
                    diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "spawn.burst", "spawnCount", null, rule.SpawnCount, MaxSubEmitterSpawnCount,
                        $"Emitter '{e.Id}' sub-emitter spawnCount must be in 1..{MaxSubEmitterSpawnCount}."));
                }
                if (!float.IsFinite(rule.Probability) || rule.Probability < 0.0f || rule.Probability > 1.0f ||
                    !float.IsFinite(rule.InheritVelocity) || rule.InheritVelocity < 0.0f || rule.InheritVelocity > 1.0f)
                {
                    diags.Add(new("OutOfRange", VfxDiagnosticSeverity.Error, doc.Id, e.Id, "spawn.burst", "subEmitters", null, null, 1.0,
                        $"Emitter '{e.Id}' sub-emitter probability and inheritVelocity must be in [0, 1]."));
                }
                adjacency[i].Add(tgt);
            }
        }

        byte[] visitState = new byte[emitterCount];
        uint[] longestChain = new uint[emitterCount];
        bool cycleReported = false;
        bool depthReported = false;

        bool Dfs(int node)
        {
            visitState[node] = 1;
            uint maxDepth = 0u;
            foreach (int next in adjacency[node])
            {
                if (visitState[next] == 1)
                {
                    if (!cycleReported)
                    {
                        cycleReported = true;
                        diags.Add(new("SubEmitterCycle", VfxDiagnosticSeverity.Error, doc.Id, doc.Emitters[node].Id, "spawn.burst", "subEmitters", null, null, null,
                            $"Sub-emitter graph contains a cycle involving '{doc.Emitters[node].Id}' -> '{doc.Emitters[next].Id}'."));
                    }
                    return false;
                }
                if (visitState[next] == 0 && !Dfs(next)) return false;
                uint candidate = 1u + longestChain[next];
                if (candidate > maxDepth) maxDepth = candidate;
            }
            if (maxDepth > MaxSubEmitterDepth)
            {
                if (!depthReported)
                {
                    depthReported = true;
                    diags.Add(new("SubEmitterMaxDepthExceeded", VfxDiagnosticSeverity.Error, doc.Id, doc.Emitters[node].Id, "spawn.burst", "subEmitters", null, maxDepth, MaxSubEmitterDepth,
                        $"Sub-emitter chain from '{doc.Emitters[node].Id}' has depth {maxDepth}, exceeding maximum {MaxSubEmitterDepth}."));
                }
                return false;
            }
            longestChain[node] = maxDepth;
            visitState[node] = 2;
            return true;
        }

        for (int i = 0; i < emitterCount; ++i)
        {
            if (visitState[i] == 0) Dfs(i);
        }

        return diags;
    }

    public static VfxCompileResult Compile(VfxEffectDocument doc, uint? mobileParticleTickBudget = null)
    {
        IReadOnlyList<VfxDiagnostic> diags = Validate(doc, mobileParticleTickBudget);
        if (diags.Any(d => d.Severity == VfxDiagnosticSeverity.Error))
        {
            return new VfxCompileResult(false, null, doc.ComputeSemanticHash(), diags);
        }

        using var ms = new MemoryStream(1024);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // Header (32 B) — matches C++ encodeVfxArtifact byte-for-byte.
        w.Write((byte)'A');
        w.Write((byte)'V');
        w.Write((byte)'F');
        w.Write((byte)'X');
        w.Write(AvfxSchemaVersion);
        w.Write(doc.TickHz);
        w.Write(doc.Seed);
        w.Write((uint)doc.Parameters.Count);
        w.Write((uint)doc.Emitters.Count);
        w.Write(0u);  // flags
        w.Write(0u);  // reserved

        WriteUtf8String(w, doc.Id);
        foreach (float v in doc.BoundsMin) w.Write(v);
        foreach (float v in doc.BoundsMax) w.Write(v);

        foreach (VfxParameterModel p in doc.Parameters)
        {
            WriteUtf8String(w, p.Id);
            w.Write((byte)p.Type);
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((byte)0);
            foreach (float v in p.DefaultValue) w.Write(v);
            w.Write(p.MinValue);
            w.Write(p.MaxValue);
        }

        foreach (VfxEmitterModel e in doc.Emitters)
        {
            WriteUtf8String(w, e.Id);
            w.Write(VfxEffectDocument.ComputeStableHash(e.Id));
            w.Write(e.Enabled ? (byte)1 : (byte)0);
            w.Write((byte)e.Space);
            w.Write((byte)e.EmitShape);
            w.Write((byte)e.RenderMode);
            w.Write((byte)e.BlendMode);
            w.Write((byte)e.ProceduralShape);
            w.Write(e.FlipbookCols);
            w.Write(e.FlipbookRows);

            w.Write(e.StartTick);
            w.Write(e.BurstCount);
            w.Write(e.RatePerSecond);
            w.Write(e.EmitDurationTicks);
            w.Write(e.LoopCount);
            w.Write(e.LoopPeriodTicks);
            w.Write(e.Capacity);

            foreach (float v in e.LocalOffset) w.Write(v);
            w.Write(e.ShapeRadius);
            w.Write(e.ConeAngleRadians);
            w.Write(e.SpeedMin);
            w.Write(e.SpeedMax);
            w.Write(e.TiltMinRadians);
            w.Write(e.TiltMaxRadians);
            w.Write(e.LifeTicksMin);
            w.Write(e.LifeTicksMax);
            w.Write(e.SizeMin);
            w.Write(e.SizeMax);
            w.Write(e.RotationMinRadians);
            w.Write(e.RotationMaxRadians);
            foreach (float v in e.BaseColorRgba) w.Write(v);

            w.Write(e.HdrIntensity);
            foreach (float v in e.Gravity) w.Write(v);
            w.Write(e.Drag);
            w.Write(e.AngularVelocityMin);
            w.Write(e.AngularVelocityMax);
            w.Write(e.StretchFactor);
            w.Write(e.StretchMinLength);
            w.Write(e.FlipbookFps);
            w.Write(e.Buoyancy);
            foreach (float v in e.SizeOverLifeLut) w.Write(v);
            foreach (float v in e.ColorOverLifeLut) w.Write(v);

            w.Write(e.TextureSlotIndex);
            w.Write(e.IntensityParamWeight);
            w.Write(e.TintParamWeight);
            w.Write(0u);
            w.Write(0u);

            // Spec 0285 F2 extension block (32 B per emitter) — byte-identical to C++ encodeVfxArtifact.
            w.Write(e.FlipbookBlend ? (byte)1 : (byte)0);
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write(e.SoftFadeMeters);
            w.Write(e.RibbonMaxPoints);
            w.Write(e.RibbonMinSegmentDist);
            w.Write(e.RibbonTeleportDist);
            w.Write(e.RibbonUvTileLength);
            w.Write(e.RibbonWidth);
            w.Write(0u);

            // Spec 0289 F3 extension block (16 B header + 20 B per sub-emitter rule) — byte-identical to C++ encodeVfxArtifact.
            w.Write(e.TriggeredOnly ? (byte)1 : (byte)0);
            w.Write((byte)e.SubEmitters.Count);
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write(e.LightingInfluence);
            w.Write(e.FogInfluence);
            w.Write(0u);
            foreach (VfxSubEmitterRuleModel rule in e.SubEmitters)
            {
                int resolvedTarget = ResolveSubEmitterTargetIndex(doc, rule);
                w.Write((byte)rule.Trigger);
                w.Write(rule.InheritColor ? (byte)1 : (byte)0);
                w.Write((byte)0);
                w.Write((byte)0);
                w.Write((uint)resolvedTarget);
                w.Write(rule.SpawnCount);
                w.Write(rule.Probability);
                w.Write(rule.InheritVelocity);
            }

            // Spec 0290 F4 extension block (64 B per emitter) — byte-identical to C++ encodeVfxArtifact.
            w.Write((byte)e.CollisionMode);
            w.Write((byte)e.MeshShape);
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write(e.TurbulenceStrength);
            w.Write(e.TurbulenceFrequency);
            w.Write(e.TurbulenceScrollSpeed);
            w.Write(e.VortexStrength);
            w.Write(e.VortexPull);
            w.Write(e.CollisionPlaneY);
            w.Write(e.CollisionBounce);
            w.Write(e.CollisionFriction);
            w.Write(e.CollisionRadius);
            foreach (float v in e.MeshScale) w.Write(v);
            foreach (float v in e.SpinAxis) w.Write(v);

            // Spec 0291 F5 extension block (24 B per emitter) — byte-identical to C++ encodeVfxArtifact.
            w.Write((byte)e.SimulationTier);
            w.Write((byte)e.DepthCollisionMode);
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write(e.DepthCollisionThickness);
            TryParseCanonicalGuidBytes(e.CustomMeshAssetGuid, out byte[] meshGuidBytes);
            w.Write(meshGuidBytes);
        }

        w.Flush();
        return new VfxCompileResult(true, ms.ToArray(), doc.ComputeSemanticHash(), diags);
    }

    private static void WriteUtf8String(BinaryWriter w, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        w.Write((uint)bytes.Length);
        w.Write(bytes);
    }
}

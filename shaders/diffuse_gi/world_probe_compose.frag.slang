#include "../common/pbr_surface.slang"
#include "../deferred_opaque_probe/camera.slang"
#include "../deferred_opaque_probe/records.slang"
#include "../deferred_opaque_probe/diffuse_lighting.slang"
#include "roma_common.slang"

struct WorldProbeComposePush {
    float4 projection;        // fx, fy, cx, cy
    uint2 extent;
    float2 projectionOffset;
    uint debugMode;           // 0 = Final, 1 = GiOnly (linear), 2 = WorldWeight
    uint blackEnvironment;
    float exposureScale;
    uint pad;
};

[[vk::push_constant]]
ConstantBuffer<WorldProbeComposePush> compose;

[[vk::binding(1, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(2, 0)]] Sampler2D<float4> sceneColor;
[[vk::binding(3, 0)]] Sampler2D<float4> sceneShading;
[[vk::binding(4, 0)]] Sampler2D<float4> scenePayload;
[[vk::binding(5, 0)]] Sampler2D<float4> sceneSurface;
#if WORLD_PROBE_AO
[[vk::binding(6, 0)]] Sampler2D<float2> sceneVisibility;
#endif
[[vk::binding(6 + WORLD_PROBE_AO, 0)]] Sampler2D dfgLutSampler;

[[vk::binding(10, 0)]] StructuredBuffer<WorldProbeParams> probeParamsBuf;
[[vk::binding(11, 0)]] StructuredBuffer<WorldProbeSlot> probeSlots;

float viewDepthFromHw(float hwDepth) {
    return compose.projection.w / (hwDepth + compose.projection.z);
}

float3 viewPosFromPixel(int2 pixel, float depth) {
    float2 ndc = (float2(pixel) + 0.5) / float2(compose.extent) * 2.0 - 1.0;
    return float3((ndc + compose.projectionOffset) * compose.projection.xy, -1.0) * depth;
}

float heightFogTransmittance(float3 worldPos) {
    if (camera.fog.density <= 0.0) return 1.0;
    return 1.0 - heightFogAmount(worldPos);
}

bool receivesWorldGi(float materialClass, float metallic, float depth) {
    bool standard = materialClass == 1.0 || materialClass == 2.0 || materialClass == 4.0;
    return standard && metallic <= 0.95 && isfinite(depth) && depth > 0.0 && depth <= 65000.0;
}

float4 evaluateWorldProbeIrradiance(WorldProbeParams params, float3 worldPos, float3 worldN, float3 viewDir) {
    float spacing = max(params.gridOriginAndSpacing.w, 1e-4);
    float3 gridOrigin = params.gridOriginAndSpacing.xyz;
    int3 dims = int3(params.gridDimsAndTotal.xyz);
    if (dims.x <= 1 || dims.y <= 1 || dims.z <= 1) return float4(0.0);

    float3 biasedPos = worldPos + worldN * params.biasAndTemporal.x + viewDir * params.biasAndTemporal.y;
    float3 gridCoord = (biasedPos - gridOrigin) / spacing;
    float3 maxGrid = float3(dims - 1);

    // Controlled extrapolation up to 0.75 cell beyond the outermost probe layer; smooth falloff outside.
    float3 over = max(max(-gridCoord, gridCoord - maxGrid), float3(0.0));
    float maxOver = max(over.x, max(over.y, over.z));
    float domainFade = saturate(1.0 - max(maxOver - 0.75, 0.0) / 0.5);
    if (domainFade <= 0.0) return float4(0.0);

    float3 clampedCoord = clamp(gridCoord, float3(0.0), maxGrid - 1e-4);
    int3 baseCell = int3(floor(clampedCoord));
    float3 alpha = clampedCoord - float3(baseCell);

    float dMax = max(params.probeTuning.x, 1e-3);
    float gamma = max(params.probeTuning.z, 0.5);
    float varianceFloor = max(params.probeTuning.w, 1e-5);

    float3 sumIrr = float3(0.0);
    float sumWeight = 0.0;
    float sumValidSlotWeight = 0.0;

    [unroll]
    for (int i = 0; i < 8; ++i) {
        int3 off = int3(i & 1, (i >> 1) & 1, (i >> 2) & 1);
        int3 cell = clamp(baseCell + off, int3(0), dims - 1);
        uint slotIdx = uint(cell.x + dims.x * (cell.y + dims.y * cell.z));
        WorldProbeSlot slot = probeSlots[slotIdx];
        uint flags = asuint(slot.posAndFlags.w);
        if ((flags & 3u) != 3u) continue;

        float3 trilin3 = lerp(1.0 - alpha, alpha, float3(off));
        float trilin = trilin3.x * trilin3.y * trilin3.z;
        if (trilin <= 1e-6) continue;

        float3 probePos = slot.posAndFlags.xyz;
        float3 toPoint = biasedPos - probePos;
        float dist = length(toPoint);
        float3 probeToPoint = dist > 1e-5 ? (toPoint / dist) : -worldN;

        // Soft back-face suppression against probes behind the receiving plane.
        float3 toProbe = -probeToPoint;
        float normalFacing = pow(saturate(dot(worldN, toProbe) * 0.5 + 0.5), 2.0) + 0.05;

        // Chebyshev visibility from 8x8 octahedral distance moments.
        float r = saturate(dist / dMax);
        float2 mom = sampleProbeMoments(probeSlots, slotIdx, probeToPoint);
        float vis = 1.0;
        if (r > mom.x) {
            float variance = max(mom.y - mom.x * mom.x, varianceFloor);
            float diff = r - mom.x;
            vis = variance / (variance + diff * diff);
        }
        float visW = pow(saturate(vis), gamma);

        float4 irrAndConf = sampleProbeIrradiance(probeSlots, slotIdx, worldN);
        float w = trilin * normalFacing * visW * saturate(irrAndConf.a);
        sumIrr += irrAndConf.rgb * w;
        sumWeight += w;
        sumValidSlotWeight += trilin * saturate(irrAndConf.a);
    }

    if (sumWeight <= 1e-6) return float4(0.0);
    float3 irr = sumIrr / sumWeight;
    float confidence = saturate(sumValidSlotWeight * domainFade);
    return float4(max(irr, float3(0.0)), confidence);
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int2 pixel = int2(position.xy);
    int3 address = int3(pixel, 0);
    float4 base = sceneColor.Load(address);

    float hwDepth = sceneDepth.Load(address);
    if (hwDepth >= 1.0) {
        return compose.debugMode == 0u ? base : float4(0.0, 0.0, 0.0, 1.0);
    }

    float depth = viewDepthFromHw(hwDepth);
    float materialClass = scenePayload.Load(address).a;
    float4 shading = sceneShading.Load(address);
    if (!receivesWorldGi(materialClass, shading.w, depth)) {
        return compose.debugMode == 0u ? base : float4(0.0, 0.0, 0.0, 1.0);
    }

    float3 worldN = decodeOctahedralNormal(shading.xy);
    if (!all(isfinite(worldN)) || dot(worldN, worldN) < 0.5) {
        return compose.debugMode == 0u ? base : float4(0.0, 0.0, 0.0, 1.0);
    }

    float3 viewPos = viewPosFromPixel(pixel, depth);
    float3 relativePos = mul(transpose((float3x3)camera.view), viewPos);
    float3 worldPos = camera.cameraWorldPosition + relativePos;
    float3 viewDir = normalize(-relativePos);

    WorldProbeParams params = probeParamsBuf[0];
    float4 worldIrr = evaluateWorldProbeIrradiance(params, worldPos, worldN, viewDir);
    float ww = worldIrr.a;

    if (compose.debugMode == 2u) {
        return float4(ww, ww, ww, 1.0);
    }

    float4 surface = sceneSurface.Load(address);
    float transmittance = heightFogTransmittance(worldPos);

    if (materialClass == 1.0) {
        float3 lambertGi = (surface.rgb * (1.0 - shading.w) / kRomaPi) * worldIrr.rgb * ww;
        if (compose.debugMode == 1u) return float4(max(lambertGi, 0.0), 1.0);
        return float4(max(base.rgb + lambertGi * transmittance, 0.0), base.a);
    }

    float ndotv = max(dot(worldN, viewDir), kMinDot);
    float3 f0 = lerp(float3(0.04), surface.rgb, shading.w);
    float2 dfg = dfgLutSampler.SampleLevel(float2(ndotv, shading.z), 0.0).rg;
    float3 energyComp = evaluatePbrSpecularEnergyCompensation(f0, dfg);
    float3 specAlbedo = evaluatePbrSpecularAlbedo(f0, dfg, energyComp);
    DEFERRED_DIFFUSE_IBL_TERMS(specAlbedo, shading.w, surface.rgb, worldN);

    float matVis = surface.a;
    float3 diffuseVisInBase = float3(matVis);
#if WORLD_PROBE_AO
    if (materialClass == 2.0) {
        diffuseVisInBase = DEFERRED_DIFFUSE_VISIBILITY(matVis, sceneVisibility.Load(address).r, surface.rgb);
    }
#endif
    float3 diffuseInBase = diffuseVisInBase * diffuse;
    float3 responseWorld = (kd * surface.rgb / kRomaPi) * diffuseVisInBase * worldIrr.rgb;
    if (compose.debugMode == 1u) return float4(max(responseWorld * ww, 0.0), 1.0);

    float3 diffuseNew = lerp(diffuseInBase, responseWorld, ww);
    return float4(max(base.rgb + (diffuseNew - diffuseInBase) * transmittance, 0.0), base.a);
}

// Spec 0309 / ADR 0343: Full-resolution 2x2 bilateral upsample & energy-conserving Specular GI compose pass.
#include "../common/pbr_surface.slang"
#include "../deferred_opaque_probe/camera.slang"
#include "../deferred_opaque_probe/records.slang"
#include "../deferred_opaque_probe/diffuse_lighting.slang"
#include "specular_gi_common.slang"

struct SpecularComposePush {
    uint4  extentAndHalf;       // {width, height, halfW, halfH}
    float4 projection;          // {1/P[0][0], 1/P[1][1], P[2][2], P[2][3]}
    float4 offsetAndMaxRough;   // {P[0][2], P[1][2], maxRoughness, 0.0}
    uint4  flagsAndDebug;       // {flags (bit0=hasEnv, bit1=hasAo, bit2=blackSky), debugMode (0..3), 0, 0}
};
[[vk::push_constant]] ConstantBuffer<SpecularComposePush> push;

[[vk::binding(1, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(2, 0)]] Sampler2D<float4> sceneColor;
[[vk::binding(3, 0)]] Sampler2D<float4> sceneSurface;
[[vk::binding(4, 0)]] Sampler2D<float4> sceneShading;
[[vk::binding(5, 0)]] Sampler2D<float4> scenePayload;
[[vk::binding(6, 0)]] SamplerCube environmentSampler;
[[vk::binding(7, 0)]] Sampler2D dfgLutSampler;
[[vk::binding(8, 0)]] Sampler2D visibilitySampler;
[[vk::binding(10, 0)]] StructuredBuffer<uint2> filteredSpecBuf;

struct VertexInput { [[vk::location(0)]] float2 position; };

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    return float4(input.position, 0.0, 1.0);
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int2 px = int2(position.xy);
    int3 addr = int3(px, 0);
    float4 base = sceneColor.Load(addr);
    uint debugMode = push.flagsAndDebug.y;

    // Fast path: rough surfaces skip depth, payload, upsample, and IBL evaluation completely.
    float4 shading = sceneShading.Load(addr);
    float roughness = clamp(shading.z, 0.0, 1.0);
    float roughWeight = specularGiRoughnessWeight(roughness, push.offsetAndMaxRough.z);
    if (roughWeight <= 1e-4) {
        return (debugMode != 0u) ? float4(0.0, 0.0, 0.0, 1.0) : base;
    }

    float hwDepth = sceneDepth.Load(addr);
    float matClass = baseDeferredMaterialClass(scenePayload.Load(addr).a);
    bool validMat = (matClass == 1.0 || matClass == 2.0 || matClass == 4.0);
    if (hwDepth >= 1.0 || !validMat) {
        return (debugMode != 0u) ? float4(0.0, 0.0, 0.0, 1.0) : base;
    }

    float viewZ = push.projection.w / (hwDepth + push.projection.z);
    if (!isfinite(viewZ) || viewZ <= 0.0 || viewZ > 65000.0) {
        return (debugMode != 0u) ? float4(0.0, 0.0, 0.0, 1.0) : base;
    }

    float3 worldN = decodeOctahedralNormal(shading.xy);
    if (!all(isfinite(worldN)) || dot(worldN, worldN) < 0.5) {
        return (debugMode != 0u) ? float4(0.0, 0.0, 0.0, 1.0) : base;
    }

    // 2x2 depth/normal/roughness-aware bilateral upsample aligned to trace's sub-pixel jitter offset,
    // plus grazing-rim nearest-valid fallback to avoid sky-IBL dark rings on curved silhouettes.
    int2 ext = int2(push.extentAndHalf.xy);
    int2 halfExt = int2(push.extentAndHalf.zw);
    int scale = ((push.flagsAndDebug.x & 8u) != 0u) ? 4 : 2;
    int2 tapOff = specTraceSubpixelOffset(roughness, push.flagsAndDebug.z, scale);
    float2 hf = (float2(px) + 0.5) / float(scale) - 0.5;
    int2 h0 = int2(floor(hf));
    float2 hFrac = saturate(hf - float2(h0));

    float3 sumRad = float3(0.0);
    float sumConf = 0.0;
    float sumW = 0.0;
    float bestTapW = -1.0;
    uint bestSrc = kSpecHitSky;
    float3 fallbackRad = float3(0.0);
    float fallbackConf = 0.0;
    float fallbackScore = -1.0;
    uint fallbackSrc = kSpecHitSky;

    [unroll]
    for (int dy = 0; dy <= 1; ++dy) {
        [unroll]
        for (int dx = 0; dx <= 1; ++dx) {
            int2 hp = clamp(h0 + int2(dx, dy), int2(0), halfExt - 1);
            uint2 packed = filteredSpecBuf[uint(hp.y) * uint(halfExt.x) + uint(hp.x)];
            if (((packed.y >> 16u) & 0xFFu) == 0u) continue;
            UnpackedSpecSample s = unpackSpecSample(packed);
            if (s.confidence <= 0.005) continue;

            int2 tapFull = min(hp * scale + tapOff, ext - 1);
            float tHwZ = sceneDepth.Load(int3(tapFull, 0));
            if (tHwZ >= 1.0) continue;
            float4 tShading = sceneShading.Load(int3(tapFull, 0));
            float tZ = push.projection.w / (tHwZ + push.projection.z);
            float zRel = abs(tZ - viewZ) / max(viewZ, 0.1);
            float3 tN = decodeOctahedralNormal(tShading.xy);
            float nDot = dot(worldN, tN);
            float rDiff = abs(clamp(tShading.z, 0.0, 1.0) - roughness);

            if (zRel < 0.25 && nDot > 0.35 && rDiff < 0.35) {
                float score = (1.0 - zRel * 4.0) * max(nDot, 0.0) * s.confidence;
                if (score > fallbackScore) {
                    fallbackScore = score;
                    fallbackRad = s.radiance;
                    fallbackConf = s.confidence;
                    fallbackSrc = s.hitSource;
                }
            }

            float zW = saturate(1.0 - zRel / 0.12);
            if (zW <= 1e-4) continue;
            float nW = smoothstep(0.70, 0.98, nDot);
            float rW = saturate(1.0 - rDiff / 0.25);
            float bilW = ((dx == 0) ? (1.0 - hFrac.x) : hFrac.x) * ((dy == 0) ? (1.0 - hFrac.y) : hFrac.y);
            float w = max(bilW, 0.05) * zW * nW * rW;
            if (w <= 1e-5) continue;

            sumRad += s.radiance * (s.confidence * w);
            sumConf += s.confidence * w;
            sumW += w;
            if (w * s.confidence > bestTapW) {
                bestTapW = w * s.confidence;
                bestSrc = s.hitSource;
            }
        }
    }

    float conf = (sumW > 1e-5) ? saturate(sumConf / sumW) : fallbackConf;
    float3 specGiRad = (sumConf > 1e-5) ? max(sumRad / sumConf, float3(0.0)) : max(fallbackRad, float3(0.0));
    if (sumW <= 1e-5 && fallbackScore >= 0.0) bestSrc = fallbackSrc;
    float specWeight = saturate(roughWeight * conf);

    if (debugMode == 2u) {
        return float4(specWeight, specWeight, specWeight, 1.0);
    }
    if (debugMode == 3u) {
        float3 srcCol = float3(0.05, 0.08, 0.20);
        if (conf > 0.01) {
            if (bestSrc == kSpecHitSsr) srcCol = float3(0.10, 0.90, 0.25);
            else if (bestSrc == kSpecHitRoma) srcCol = float3(0.10, 0.82, 0.98);
            else if (bestSrc == kSpecHitFar) srcCol = float3(0.96, 0.76, 0.16);
        }
        return float4(srcCol, 1.0);
    }

    // Fast path: sky-reflecting miss pixels keep existing prefiltered IBL without extra GBuffer/cubemap fetches.
    if (specWeight <= 1e-4) {
        return (debugMode != 0u) ? float4(0.0, 0.0, 0.0, 1.0) : base;
    }

    float2 ndc = (float2(px) + 0.5) / float2(ext) * 2.0 - 1.0;
    float3 viewPos = float3((ndc + push.offsetAndMaxRough.xy) * push.projection.xy, -1.0) * viewZ;
    float3 relWorld = mul(transpose((float3x3)camera.view), viewPos);
    float3 worldPos = camera.cameraWorldPosition + relWorld;
    float3 worldV = normalize(-relWorld);
    float ndotv = max(dot(worldN, worldV), kMinDot);

    float4 surface = sceneSurface.Load(addr);
    float3 baseColor = surface.rgb;
    float matVis = surface.a;
    float metallic = clamp(shading.w, 0.0, 1.0);
    float3 f0 = lerp(float3(0.04), baseColor, metallic);

    uint flags = push.flagsAndDebug.x;
    bool hasEnv = (flags & 1u) != 0u;
    bool hasAo = (flags & 2u) != 0u;
    bool hasIbl = hasEnv && (matClass == 2.0 || matClass == 4.0);

    float3 specAlbedo;
    float3 oldSpecIbl = float3(0.0);
    float specularVis = matVis;

    if (hasIbl) {
        float2 dfg = dfgLutSampler.SampleLevel(float2(ndotv, roughness), 0.0).rg;
        float3 energyComp = evaluatePbrSpecularEnergyCompensation(f0, dfg);
        specAlbedo = evaluatePbrSpecularAlbedo(f0, dfg, energyComp);
        float lod = evaluatePbrEnvironmentMipLevel(roughness, 8.0);
        float3 dominantDir = evaluatePbrSpecularDominantDirection(worldN, worldV, roughness);
        oldSpecIbl = environmentSampler.SampleLevel(dominantDir, lod).rgb * specAlbedo;
        if (hasAo && matClass == 2.0) {
            float aoVis = visibilitySampler.Load(addr).r;
            specularVis = min(matVis, evaluatePbrSpecularOcclusion(ndotv, aoVis, roughness));
        }
    } else {
        float3 maxF = max(float3(1.0 - roughness), f0);
        specAlbedo = f0 + (maxF - f0) * pow(saturate(1.0 - ndotv), 5.0);
    }

    float transmittance = (camera.fog.density > 0.0) ? (1.0 - heightFogAmount(worldPos)) : 1.0;
    float3 specNew = specGiRad * specAlbedo;

    if (debugMode == 1u) {
        return float4(max(specNew * specularVis * specWeight, float3(0.0)), 1.0);
    }

    float3 finalSpec = hasIbl ? lerp(oldSpecIbl, specNew, specWeight) : (specNew * specWeight);
    float3 delta = (finalSpec - oldSpecIbl) * specularVis * transmittance;
    return float4(max(base.rgb + delta, float3(0.0)), base.a);
}

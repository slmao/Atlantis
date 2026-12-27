// Spec 0309 / ADR 0343: LDS-cached 3x3 A-Trous roughness & contact-hardening bilateral filter (uncontaminated).
#include "../deferred_opaque_probe/records.slang"
#include "specular_gi_common.slang"

[[vk::binding(0, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(1, 0)]] Sampler2D<float4> sceneShading;
[[vk::binding(2, 0)]] StructuredBuffer<SpecularGiParams> specParamsBuf;
[[vk::binding(3, 0)]] StructuredBuffer<uint2> rawSpecHistory;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint2> filteredSpecOut;

// 12x12 LDS tile (8x8 workgroup + 2-texel halo for stride 1 and stride 2 A-Trous) = 4.0 KiB total.
groupshared float  gZ[144];
groupshared float4 gNormRough[144];
groupshared uint2  gSpec[144];

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID) {
    SpecularGiParams sp = specParamsBuf[0];
    int2 halfExt = int2(sp.extentAndHalf.zw);
    int2 ext = int2(sp.extentAndHalf.xy);
    int2 tileBase = int2(gid.xy) * 8 - int2(2, 2);
    uint localLinear = gtid.y * 8u + gtid.x;

    // Cooperatively load the 12x12 tile once (2..3 loads/thread -> zero redundant VRAM fetches in the filter loop).
    uint frameIdx = sp.frameAndFlags.x;
    int2 jitterOff = int2(int(frameIdx & 1u), int((frameIdx >> 1u) & 1u));
    bool hasJitter = (jitterOff.x != 0 || jitterOff.y != 0);
    for (uint i = localLinear; i < 144u; i += 64u) {
        int lx = int(i % 12u);
        int ly = int(i / 12u);
        int2 hp = clamp(tileBase + int2(lx, ly), int2(0), halfExt - 1);
        uint2 packed = rawSpecHistory[uint(hp.y) * uint(halfExt.x) + uint(hp.x)];
        gSpec[i] = packed;
        if (((packed.y >> 16u) & 0xFFu) == 0u) {
            gZ[i] = -1.0;
            gNormRough[i] = float4(0.0, 0.0, 0.0, 1.0);
        } else {
            // Speculatively load jittered subpixel (matches specTraceSubpixelOffset's roughness < 0.12 cutoff).
            int2 fullPx = min(hp * 2 + jitterOff, ext - 1);
            float4 sh = sceneShading.Load(int3(fullPx, 0));
            if (hasJitter && sh.z < 0.12) {
                int2 basePx = min(hp * 2, ext - 1);
                float4 baseSh = sceneShading.Load(int3(basePx, 0));
                if (baseSh.z < 0.12) {
                    fullPx = basePx;
                    sh = baseSh;
                }
            }
            float hwZ = sceneDepth.Load(int3(fullPx, 0));
            if (hwZ >= 1.0) {
                gZ[i] = -1.0;
                gNormRough[i] = float4(0.0, 0.0, 0.0, 1.0);
            } else {
                gZ[i] = sp.projection.w / (hwZ + sp.projection.z);
                gNormRough[i] = float4(decodeOctahedralNormal(sh.xy), clamp(sh.z, 0.0, 1.0));
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();

    if (int(tid.x) >= halfExt.x || int(tid.y) >= halfExt.y) return;
    uint outIdx = tid.y * uint(halfExt.x) + tid.x;
    int cx = int(gtid.x) + 2;
    int cy = int(gtid.y) + 2;
    uint cIdx = uint(cy * 12 + cx);

    uint2 selfPacked = gSpec[cIdx];
    UnpackedSpecSample self = unpackSpecSample(selfPacked);
    float selfZ = gZ[cIdx];
    if (self.confidence <= 0.001 || selfZ <= 0.0 || sp.viewRow2AndOverride.w >= 0.0) {
        filteredSpecOut[outIdx] = selfPacked;
        return;
    }

    float4 selfNR = gNormRough[cIdx];
    float3 selfN = selfNR.xyz;
    float selfRough = selfNR.w;
    if (!all(isfinite(selfN)) || dot(selfN, selfN) < 0.5) {
        filteredSpecOut[outIdx] = selfPacked;
        return;
    }

    // Smooth mirrors (< 0.08): preserve razor-sharp edges, only suppress isolated 1-texel rim/SSR speckles.
    if (selfRough < 0.08) {
        float3 nbSum = float3(0.0);
        float nbW = 0.0;
        uint nbCnt = 0u;
        float selfLum = dot(self.radiance, float3(0.2126, 0.7152, 0.0722));
        float nbMinLum = 1e30;
        float nbMaxLum = 0.0;
        [unroll]
        for (int dy = -1; dy <= 1; ++dy) {
            [unroll]
            for (int dx = -1; dx <= 1; ++dx) {
                if (dx == 0 && dy == 0) continue;
                uint nIdx = uint((cy + dy) * 12 + (cx + dx));
                float nbZ = gZ[nIdx];
                if (nbZ <= 0.0) continue;
                if (abs(nbZ - selfZ) / max(selfZ, 0.1) > 0.10) continue;
                float4 nbNR = gNormRough[nIdx];
                if (abs(nbNR.w - selfRough) > 0.10 || dot(selfN, nbNR.xyz) < 0.80) continue;
                UnpackedSpecSample nb = unpackSpecSample(gSpec[nIdx]);
                if (nb.confidence <= 0.01 || !all(isfinite(nb.radiance))) continue;
                float l = dot(nb.radiance, float3(0.2126, 0.7152, 0.0722));
                nbMinLum = min(nbMinLum, l);
                nbMaxLum = max(nbMaxLum, l);
                nbSum += nb.radiance * nb.confidence;
                nbW += nb.confidence;
                ++nbCnt;
            }
        }
        float3 outMirror = self.radiance;
        if (nbCnt >= 4u && nbW > 1e-5) {
            float3 nbMean = nbSum / nbW;
            if (selfLum > nbMaxLum * 2.2 + 0.25 && selfLum > 1e-5) {
                outMirror = lerp(self.radiance, nbMean, 0.75);
            } else if (selfLum < nbMinLum * 0.35 && nbMinLum > 0.10) {
                outMirror = lerp(self.radiance, nbMean, 0.75);
            }
        }
        filteredSpecOut[outIdx] = packSpecSample(max(outMirror, float3(0.0)), self.hitDist, self.confidence, self.age, self.hitSource);
        return;
    }

    // Contact-hardening & roughness-adaptive LDS filter (3x3 for mid-gloss, 12-tap diamond r<=2 for rough >= 0.16).
    float contactScale = saturate((self.hitDist - 0.12) / 1.2);
    float roughScale = smoothstep(0.07, 0.30, selfRough);
    float blurStrength = roughScale * (0.45 + 0.55 * contactScale);
    bool wideKernel = (selfRough >= 0.16);
    float sigma2 = max((wideKernel ? 4.4 : 1.6) * max(blurStrength, 0.30), 0.55);
    float minNDot = lerp(0.86, 0.50, smoothstep(0.08, 0.32, selfRough));
    float maxZRel = lerp(0.09, 0.16, smoothstep(0.08, 0.32, selfRough));

    float centerW = max(self.confidence, 0.15);
    float3 sumRad = self.radiance * centerW;
    float sumConf = self.confidence * centerW;
    float sumW = centerW;

    float3 nbOnlySum = float3(0.0);
    float nbOnlyW = 0.0;
    uint nbCount = 0u;

    static const int2 kOffsets[12] = {
        int2(-1, -1), int2(0, -1), int2(1, -1),
        int2(-1,  0),              int2(1,  0),
        int2(-1,  1), int2(0,  1), int2(1,  1),
        int2(-2,  0), int2(2,  0), int2(0, -2), int2(0,  2),
    };
    uint tapLimit = wideKernel ? 12u : 8u;

    [loop]
    for (uint t = 0u; t < tapLimit; ++t) {
        int2 d = kOffsets[t];
        uint nIdx = uint((cy + d.y) * 12 + (cx + d.x));
        float nbZ = gZ[nIdx];
        if (nbZ <= 0.0) continue;

        float zRel = abs(nbZ - selfZ) / max(selfZ, 0.1);
        if (zRel > maxZRel) continue;

        float4 nbNR = gNormRough[nIdx];
        if (abs(nbNR.w - selfRough) > 0.18) continue;
        float nDot = dot(selfN, nbNR.xyz);
        if (nDot < minNDot) continue;

        UnpackedSpecSample nb = unpackSpecSample(gSpec[nIdx]);
        if (nb.confidence <= 0.01 || !all(isfinite(nb.radiance))) continue;

        float spW = exp(-float(d.x * d.x + d.y * d.y) / sigma2);
        float zW = saturate(1.0 - zRel / maxZRel);
        float nW = smoothstep(minNDot, min(minNDot + 0.25, 0.99), nDot);
        float rW = saturate(1.0 - abs(nbNR.w - selfRough) / 0.18);
        float w = spW * zW * nW * rW * nb.confidence;
        if (w <= 1e-5) continue;

        sumRad += nb.radiance * w;
        sumConf += nb.confidence * w;
        sumW += w;
        nbOnlySum += nb.radiance * w;
        nbOnlyW += w;
        ++nbCount;
    }

    float3 outRad = (sumW > 1e-5) ? (sumRad / sumW) : self.radiance;
    float outConf = (sumW > 1e-5) ? saturate(sumConf / sumW) : self.confidence;

    // Suppress isolated single-texel glossy bright fireflies & dark speckles while preserving broad highlights.
    if (nbCount >= 3u && nbOnlyW > 1e-5) {
        float3 nbMean = nbOnlySum / nbOnlyW;
        float selfLum = dot(outRad, float3(0.2126, 0.7152, 0.0722));
        float nbLum = dot(nbMean, float3(0.2126, 0.7152, 0.0722));
        float maxLum = nbLum * 1.85 + 0.12;
        if (selfLum > maxLum && selfLum > 1e-5) {
            outRad *= (maxLum / selfLum);
        } else if (selfRough >= 0.14 && nbLum > 0.02 && selfLum < nbLum * 0.42) {
            outRad = lerp(outRad, nbMean, 0.75);
        }
    }

    if (!all(isfinite(outRad))) outRad = self.radiance;
    filteredSpecOut[outIdx] = packSpecSample(max(outRad, float3(0.0)), self.hitDist, outConf, self.age, self.hitSource);
}

// Spec 0309 + Spec 0335 / ADR 0369: 2-pass LDS-cached variance-guided SVGF A-Trous Specular GI denoiser.
#include "../deferred_opaque_probe/records.slang"
#include "specular_gi_common.slang"

[[vk::push_constant]] ConstantBuffer<SpecularFilterPush> push;

[[vk::binding(0, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(1, 0)]] Sampler2D<float4> sceneShading;
[[vk::binding(2, 0)]] StructuredBuffer<SpecularGiParams> specParamsBuf;
[[vk::binding(3, 0)]] StructuredBuffer<uint2> rawSpecHistory;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint2> filteredSpecOut;
[[vk::binding(5, 0)]] StructuredBuffer<uint> inVarianceBuf;
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> outVarianceBuf;

// 12x12 LDS tile (Pass 0 uses 10x10 = 100 texels, Pass 1 uses 12x12 = 144 texels with tile-level early-out).
groupshared float  gZ[144];
groupshared float4 gNormRough[144];
groupshared uint2  gSpec[144];
groupshared float  gVar[144];
groupshared uint   gOutVarHalf[64];
groupshared uint   gTileNeedsPass1;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID) {
    SpecularGiParams sp = specParamsBuf[0];
    int2 halfExt = int2(sp.extentAndHalf.zw);
    int2 ext = int2(sp.extentAndHalf.xy);
    uint localLinear = gtid.y * 8u + gtid.x;
    uint halfW = uint(halfExt.x);
    uint frameIdx = sp.frameAndFlags.x;
    int scale = specTraceScale(sp.frameAndFlags.z);
    int2 jitterOff = specTraceSubpixelOffset(0.5, frameIdx, scale);
    bool hasJitter = (jitterOff.x != 0 || jitterOff.y != 0);

    bool inBounds = (int(tid.x) < halfExt.x && int(tid.y) < halfExt.y);
    uint outIdx = inBounds ? (tid.y * halfW + tid.x) : 0u;
    int step = max(int(push.stepSize), 1);
    bool isSecondPass = (push.passIndex > 0u);

    // Pass 1 tile-level early-out: skip 12x12 halo depth/normal loads completely on converged/matte/mirror tiles.
    if (isSecondPass) {
        if (localLinear == 0u) gTileNeedsPass1 = 0u;
        GroupMemoryBarrierWithGroupSync();
        uint2 centerPacked = uint2(0u, 0u);
        if (inBounds) {
            centerPacked = rawSpecHistory[outIdx];
            if (((centerPacked.y >> 16u) & 0xFFu) != 0u && sp.viewRow2AndOverride.w < 0.0) {
                int2 fullPx = min(int2(tid.xy) * scale + jitterOff, ext - 1);
                float r = clamp(sceneShading.Load(int3(fullPx, 0)).z, 0.0, 1.0);
                if (r >= 0.14) {
                    UnpackedSpecSample cs = unpackSpecSample(centerPacked);
                    float cv = loadSpecVariance(inVarianceBuf, int2(tid.xy), halfW);
                    float cLum = dot(cs.radiance, float3(0.2126, 0.7152, 0.0722));
                    float relStd = sqrt(max(cv, 0.0)) / max(cLum, 0.06);
                    if (cs.age < 8u || relStd >= 0.08) {
                        gTileNeedsPass1 = 1u;
                    }
                }
            }
        }
        GroupMemoryBarrierWithGroupSync();
        if (gTileNeedsPass1 == 0u) {
            if (inBounds) filteredSpecOut[outIdx] = centerPacked;
            return;
        }
    }

    int halo = isSecondPass ? 2 : 1;
    uint tileDim = isSecondPass ? 12u : 10u;
    uint tileTexels = tileDim * tileDim;
    int2 tileBase = int2(gid.xy) * 8 - int2(halo, halo);

    for (uint i = localLinear; i < tileTexels; i += 64u) {
        int lx = int(i % tileDim);
        int ly = int(i / tileDim);
        int2 hp = clamp(tileBase + int2(lx, ly), int2(0), halfExt - 1);
        uint2 packed = rawSpecHistory[uint(hp.y) * halfW + uint(hp.x)];
        gSpec[i] = packed;
        gVar[i] = loadSpecVariance(inVarianceBuf, hp, halfW);
        if (((packed.y >> 16u) & 0xFFu) == 0u) {
            gZ[i] = -1.0;
            gNormRough[i] = float4(0.0, 0.0, 0.0, 1.0);
        } else {
            int2 fullPx = min(hp * scale + jitterOff, ext - 1);
            float4 sh = sceneShading.Load(int3(fullPx, 0));
            if (hasJitter && sh.z < 0.12) {
                int2 basePx = min(hp * scale, ext - 1);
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

    int cx = int(gtid.x) + halo;
    int cy = int(gtid.y) + halo;
    int strideDim = int(tileDim);
    uint cIdx = uint(cy * strideDim + cx);

    uint2 outPacked = gSpec[cIdx];
    float outVar = gVar[cIdx];

    if (inBounds) {
        UnpackedSpecSample self = unpackSpecSample(outPacked);
        float selfZ = gZ[cIdx];
        float4 selfNR = gNormRough[cIdx];
        float3 selfN = selfNR.xyz;
        float selfRough = selfNR.w;
        bool validCenter = (self.confidence > 0.001 && selfZ > 0.0 && sp.viewRow2AndOverride.w < 0.0 &&
                            all(isfinite(selfN)) && dot(selfN, selfN) >= 0.5);

        if (validCenter) {
            float selfLum = dot(self.radiance, float3(0.2126, 0.7152, 0.0722));
            if (selfRough < 0.08) {
                if (!isSecondPass && (push.flags & kSpecFilterFlagSkipVarWrite) == 0u) {
                    float3 nbSum = float3(0.0);
                    float nbW = 0.0;
                    uint nbCnt = 0u;
                    float nbMinLum = 1e30;
                    float nbMaxLum = 0.0;
                    [unroll]
                    for (int dy = -1; dy <= 1; ++dy) {
                        [unroll]
                        for (int dx = -1; dx <= 1; ++dx) {
                            if (dx == 0 && dy == 0) continue;
                            uint nIdx = uint((cy + dy) * strideDim + (cx + dx));
                            float nbZ = gZ[nIdx];
                            if (nbZ <= 0.0 || abs(nbZ - selfZ) / max(selfZ, 0.1) > 0.10) continue;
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
                    outPacked = packSpecSample(max(outMirror, float3(0.0)), self.hitDist, self.confidence, self.age, self.hitSource);
                }
            } else {
                float relStd = sqrt(max(outVar, 0.0)) / max(selfLum, 0.06);
                bool skipSecondPass = isSecondPass && ((selfRough < 0.14) || (self.age >= 8u && relStd < 0.08));
                if (!skipSecondPass) {
                    float effVar = max(outVar, 0.0);
                    if (!isSecondPass && (push.flags & kSpecFilterFlagSkipVarWrite) == 0u) {
                        float vSum = effVar * 0.25;
                        float vW = 0.25;
                        float lSum = selfLum;
                        float l2Sum = selfLum * selfLum;
                        float lCnt = 1.0;
                        [unroll]
                        for (int vy = -1; vy <= 1; ++vy) {
                            [unroll]
                            for (int vx = -1; vx <= 1; ++vx) {
                                if (vx == 0 && vy == 0) continue;
                                uint vi = uint((cy + vy) * strideDim + (cx + vx));
                                float vz = gZ[vi];
                                if (vz <= 0.0 || abs(vz - selfZ) / max(selfZ, 0.1) > 0.15) continue;
                                float4 vnr = gNormRough[vi];
                                if (dot(selfN, vnr.xyz) < 0.65 || abs(vnr.w - selfRough) > 0.20) continue;
                                float kw = (vx == 0 || vy == 0) ? 0.125 : 0.0625;
                                vSum += gVar[vi] * kw;
                                vW += kw;
                                if (self.age < 4u) {
                                    UnpackedSpecSample vs = unpackSpecSample(gSpec[vi]);
                                    if (vs.confidence > 0.01 && all(isfinite(vs.radiance))) {
                                        float vl = dot(vs.radiance, float3(0.2126, 0.7152, 0.0722));
                                        lSum += vl;
                                        l2Sum += vl * vl;
                                        lCnt += 1.0;
                                    }
                                }
                            }
                        }
                        effVar = vSum / max(vW, 1e-4);
                        if (self.age < 4u && lCnt >= 3.0) {
                            float meanL = lSum / lCnt;
                            float spVar = max(l2Sum / lCnt - meanL * meanL, 0.0);
                            effVar = max(effVar, spVar);
                        }
                    }

                    float contactScale = saturate((self.hitDist - 0.12) / 1.2);
                    float roughScale = smoothstep(0.07, 0.32, selfRough);
                    float blurStrength = roughScale * (0.45 + 0.55 * contactScale);
                    float sigma2 = max((isSecondPass ? 5.0 : 2.2) * max(blurStrength, 0.30), 0.60);
                    float minNDot = lerp(0.86, 0.50, smoothstep(0.08, 0.32, selfRough));
                    float maxZRel = lerp(0.09, 0.16, smoothstep(0.08, 0.32, selfRough));
                    float phiL = lerp(2.2, 4.6, smoothstep(0.08, 0.45, selfRough));
                    float invLumScale = 1.0 / (phiL * sqrt(max(effVar, 0.0)) + 0.05);

                    float centerW = max(self.confidence, 0.15);
                    float3 sumRad = self.radiance * centerW;
                    float sumConf = self.confidence * centerW;
                    float sumVarW2 = effVar * (centerW * centerW);
                    float sumW = centerW;

                    float3 nbOnlySum = float3(0.0);
                    float nbOnlyW = 0.0;
                    uint nbCount = 0u;

                    static const int2 kOffs[8] = {
                        int2(-1, -1), int2(0, -1), int2(1, -1),
                        int2(-1,  0),              int2(1,  0),
                        int2(-1,  1), int2(0,  1), int2(1,  1),
                    };

                    [unroll]
                    for (uint t = 0u; t < 8u; ++t) {
                        int2 d = kOffs[t] * step;
                        uint nIdx = uint((cy + d.y) * strideDim + (cx + d.x));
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

                        float nbLum = dot(nb.radiance, float3(0.2126, 0.7152, 0.0722));
                        float spW = exp(-float(d.x * d.x + d.y * d.y) / sigma2);
                        float zW = saturate(1.0 - zRel / maxZRel);
                        float nW = smoothstep(minNDot, min(minNDot + 0.25, 0.99), nDot);
                        float rW = saturate(1.0 - abs(nbNR.w - selfRough) / 0.18);
                        // Spec 0366 R3: chroma-aware photometric edge stopping prevents equal-luma opposite-hue bleed.
                        float photoDist = max(abs(nbLum - selfLum), 0.45 * length(nb.radiance - self.radiance));
                        float lW = exp(-photoDist * invLumScale);
                        float w = spW * zW * nW * rW * lW * nb.confidence;
                        if (w <= 1e-5) continue;

                        sumRad += nb.radiance * w;
                        sumConf += nb.confidence * w;
                        sumVarW2 += gVar[nIdx] * (w * w);
                        sumW += w;
                        nbOnlySum += nb.radiance * w;
                        nbOnlyW += w;
                        ++nbCount;
                    }

                    float3 outRad = (sumW > 1e-5) ? (sumRad / sumW) : self.radiance;
                    float outConf = (sumW > 1e-5) ? saturate(sumConf / sumW) : self.confidence;
                    outVar = (sumW > 1e-5) ? max(sumVarW2 / (sumW * sumW), 0.0) : effVar;

                    if (nbCount >= 3u && nbOnlyW > 1e-5) {
                        float3 nbMean = nbOnlySum / nbOnlyW;
                        float outLum = dot(outRad, float3(0.2126, 0.7152, 0.0722));
                        float nbLum = dot(nbMean, float3(0.2126, 0.7152, 0.0722));
                        float maxLum = nbLum * 1.85 + 0.12;
                        if (outLum > maxLum && outLum > 1e-5) {
                            outRad *= (maxLum / outLum);
                        } else if (selfRough >= 0.14 && nbLum > 0.02 && outLum < nbLum * 0.42) {
                            outRad = lerp(outRad, nbMean, 0.75);
                        }
                    }

                    if (!all(isfinite(outRad))) outRad = self.radiance;
                    outPacked = packSpecSample(max(outRad, float3(0.0)), self.hitDist, outConf, self.age, self.hitSource);
                }
            }
        }
        filteredSpecOut[outIdx] = outPacked;
    }

    if (!isSecondPass && (push.flags & kSpecFilterFlagSkipVarWrite) == 0u) {
        gOutVarHalf[localLinear] = encodeSpecVarianceHalf16(outVar);
        GroupMemoryBarrierWithGroupSync();
        if ((gtid.x & 1u) == 0u && inBounds) {
            uint oddHalf = ((tid.x + 1u) < halfW) ? gOutVarHalf[localLinear + 1u] : 0u;
            outVarianceBuf[tid.y * specVarianceStrideUints(halfW) + (tid.x >> 1u)] =
                gOutVarHalf[localLinear] | (oddHalf << 16u);
        }
    }
}

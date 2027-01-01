// Spec 0309 / ADR 0343: Half-res Hybrid Specular GI compute trace:
// Roughness-adaptive GGX VNDF SSR + 4-word ROMA-2Z Near 128^3 fallback + Far 64^3 WorldProbe + parallax reprojection.
#include "../deferred_opaque_probe/records.slang"
#include "specular_gi_common.slang"
#include "roma_trace.slang"

[[vk::binding(0, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(1, 0)]] Sampler2D<float4> sceneShading;
[[vk::binding(2, 0)]] Sampler2D<float4> scenePayload;
[[vk::binding(3, 0)]] Sampler2D<float4> sceneColor;
[[vk::binding(4, 0)]] Sampler2D<float4> prevColorHistory;
[[vk::binding(5, 0)]] StructuredBuffer<SpecularGiParams> specParamsBuf;
[[vk::binding(6, 0)]] StructuredBuffer<uint2> prevSpecHistory;
[[vk::binding(7, 0)]] RWStructuredBuffer<uint2> currSpecHistory;
[[vk::binding(8, 0)]] StructuredBuffer<WorldProbeParams> worldParamsBuf;
[[vk::binding(9, 0)]] StructuredBuffer<RomaAxisGpu> axes;
[[vk::binding(10, 0)]] StructuredBuffer<uint> bomWords;
[[vk::binding(11, 0)]] StructuredBuffer<uint> romaWords;
[[vk::binding(12, 0)]] StructuredBuffer<uint> columnOffsets;
[[vk::binding(13, 0)]] StructuredBuffer<SurfaceVoxelStatic> surfaceStatic;
[[vk::binding(14, 0)]] StructuredBuffer<uint> surfaceLitRadiance;
[[vk::binding(15, 0)]] StructuredBuffer<WorldProbeSlot> prevWorldSlots;
[[vk::binding(16, 0)]] Sampler2D<float2> motionVectors;
[[vk::binding(17, 0)]] StructuredBuffer<uint> prevVarianceBuf;
[[vk::binding(18, 0)]] RWStructuredBuffer<uint> currVarianceBuf;

groupshared uint gHalfVar[64];

static const float kSpecInvalidPrevDepth = -65504.0;

// Spec 0335 / ADR 0369 & Spec 0366 R2: 2x2 bilinear disocclusion-aware history fetch (nearest for mirrors < 0.08).
bool fetchSpecHistorySample(uint halfW, uint halfH, float2 prevUv, float roughness, float currHitDist, uint currHitSrc,
                            out UnpackedSpecSample outPrev, out float outPrevVar) {
    outPrev.radiance = float3(0.0);
    outPrev.hitDist = 0.0;
    outPrev.confidence = 0.0;
    outPrev.age = 0u;
    outPrev.hitSource = kSpecHitSky;
    outPrevVar = 0.0;

    if (prevUv.x <= 0.002 || prevUv.y <= 0.002 || prevUv.x >= 0.998 || prevUv.y >= 0.998) return false;
    int2 maxHp = int2(int(halfW) - 1, int(halfH) - 1);

    if (roughness < 0.08) {
        int2 prevHp = clamp(int2(prevUv * float2(halfW, halfH)), int2(0), maxHp);
        UnpackedSpecSample cand = unpackSpecSample(prevSpecHistory[uint(prevHp.y) * halfW + uint(prevHp.x)]);
        if (cand.age == 0u || cand.confidence <= 0.01 || !all(isfinite(cand.radiance))) return false;
        float distRel = abs(cand.hitDist - currHitDist) / max(max(cand.hitDist, currHitDist), 0.5);
        if (distRel >= 0.45) return false;
        outPrev = cand;
        outPrevVar = loadSpecVariance(prevVarianceBuf, prevHp, halfW);
        return true;
    }

    float2 hf = prevUv * float2(halfW, halfH) - 0.5;
    int2 h0 = int2(floor(hf));
    float2 f = saturate(hf - float2(h0));

    float3 sumRad = float3(0.0);
    float sumDist = 0.0;
    float sumConf = 0.0;
    float sumAge = 0.0;
    float sumVar = 0.0;
    float sumW = 0.0;
    float bestTapW = -1.0;
    uint bestSrc = kSpecHitSky;

    [unroll]
    for (int dy = 0; dy <= 1; ++dy) {
        [unroll]
        for (int dx = 0; dx <= 1; ++dx) {
            int2 hp = clamp(h0 + int2(dx, dy), int2(0), maxHp);
            UnpackedSpecSample cand = unpackSpecSample(prevSpecHistory[uint(hp.y) * halfW + uint(hp.x)]);
            if (cand.age == 0u || cand.confidence <= 0.01 || !all(isfinite(cand.radiance))) continue;
            if (roughness < 0.14) {
                float distRel = abs(cand.hitDist - currHitDist) / max(max(cand.hitDist, currHitDist), 0.5);
                // Spec 0366 R2: tolerate SSR<->ROMA hit-distance step on glossy 0.08..0.14 boundary transitions.
                float maxDistRel = (cand.hitSource != currHitSrc) ? 0.70 : 0.45;
                if (distRel >= maxDistRel) continue;
            }
            float bw = ((dx == 0) ? (1.0 - f.x) : f.x) * ((dy == 0) ? (1.0 - f.y) : f.y);
            float w = max(bw, 0.02) * cand.confidence;
            sumRad += cand.radiance * w;
            sumDist += cand.hitDist * w;
            sumConf += cand.confidence * w;
            sumAge += float(cand.age) * w;
            sumVar += loadSpecVariance(prevVarianceBuf, hp, halfW) * w;
            sumW += w;
            if (w > bestTapW) {
                bestTapW = w;
                bestSrc = cand.hitSource;
            }
        }
    }
    if (sumW <= 1e-4) return false;
    float invW = 1.0 / sumW;
    outPrev.radiance = sumRad * invW;
    outPrev.hitDist = sumDist * invW;
    outPrev.confidence = saturate(sumConf * invW);
    outPrev.age = max(uint(round(sumAge * invW)), 1u);
    outPrev.hitSource = bestSrc;
    outPrevVar = max(sumVar * invW, 0.0);
    return true;
}

float specViewDepth(SpecularGiParams sp, float hwDepth) {
    return sp.projection.w / (hwDepth + sp.projection.z);
}

float2 specProjOffset(SpecularGiParams sp) {
    return float2(sp.camPosAndProjOffX.w, sp.tuningAndProjOffY.z);
}

float3 specViewPos(SpecularGiParams sp, int2 fullPx, float dist) {
    float2 ndc = (float2(fullPx) + 0.5) / float2(sp.extentAndHalf.xy) * 2.0 - 1.0;
    return float3((ndc + specProjOffset(sp)) * sp.projection.xy, -1.0) * dist;
}

float2 specProjectToUv(SpecularGiParams sp, float3 viewPt) {
    float2 ndc = viewPt.xy / (-viewPt.z * sp.projection.xy) - specProjOffset(sp);
    return ndc * 0.5 + 0.5;
}

float3 specWorldToView(SpecularGiParams sp, float3 v) {
    return float3(dot(sp.viewRow0AndExposure.xyz, v),
                  dot(sp.viewRow1AndMaxRough.xyz, v),
                  dot(sp.viewRow2AndOverride.xyz, v));
}

float3 specViewToWorld(SpecularGiParams sp, float3 v) {
    return sp.viewRow0AndExposure.xyz * v.x +
           sp.viewRow1AndMaxRough.xyz * v.y +
           sp.viewRow2AndOverride.xyz * v.z;
}

float specEdgeFade(float2 uv) {
    float2 m = min(uv, 1.0 - uv);
    return smoothstep(0.01, 0.09, min(m.x, m.y));
}

bool fetchSsrDonor(SpecularGiParams sp, int2 hitPx, float3 donorViewPos, float maxVal, out float3 outColor) {
    outColor = float3(0.0);
    if ((sp.frameAndFlags.z & kSpecFlagColorHistoryValid) != 0u) {
        float2 invExt = 1.0 / float2(sp.extentAndHalf.xy);
        bool donorDynamic = false;
        float2 prevUv = float2(-1.0, -1.0);
        float expectedLogZ = log2(max(-donorViewPos.z, 0.05));
        float zTol = 0.14;
        if ((sp.frameAndFlags.z & kSpecFlagHasMotionVectors) != 0u) {
            float2 hitMv = motionVectors.Load(int3(hitPx, 0));
            if (isfinite(hitMv.x) && isfinite(hitMv.y) && hitMv.x > -2.5) {
                donorDynamic = true;
                prevUv = (float2(hitPx) + 0.5) * invExt - hitMv;
                zTol = 0.35;
            }
        }
        bool uvValid = donorDynamic;
        if (!donorDynamic) {
            float4 prev = mul(sp.prevClipFromCurrentView, float4(donorViewPos, 1.0));
            if (all(isfinite(prev)) && prev.w > 0.0 && prev.z >= 0.0 && prev.z < prev.w) {
                prevUv = (prev.xy / prev.w) * 0.5 + 0.5;
                expectedLogZ = log2(prev.w);
                uvValid = true;
            }
        }
        if (uvValid && all(prevUv >= 0.5 * invExt) && all(prevUv <= 1.0 - 0.5 * invExt)) {
            int2 prevPx = clamp(int2(prevUv * float2(sp.extentAndHalf.xy)), int2(0), int2(sp.extentAndHalf.xy) - 1);
            float4 prevCol = prevColorHistory.Load(int3(prevPx, 0));
            if (isfinite(prevCol.a) && prevCol.a != kSpecInvalidPrevDepth &&
                abs(prevCol.a - expectedLogZ) < zTol && all(isfinite(prevCol.rgb))) {
                outColor = specClampRadianceHsv(prevCol.rgb, maxVal);
                return true;
            }
        }
    }
    float3 c = sceneColor.Load(int3(hitPx, 0)).rgb;
    if (!all(isfinite(c))) return false;
    outColor = specClampRadianceHsv(c, maxVal);
    return true;
}

// Roughness-adaptive screen-space GGX march with bisection, relative thickness validation & behind-surface miss.
bool traceScreenSpaceSpecular(SpecularGiParams sp, int2 startPx, float3 centerView, float3 viewN, float3 viewDir,
                              float roughness, float maxVal, float stepJitter,
                              out float3 outRad, out float outConf, out float outDist) {
    outRad = float3(0.0);
    outConf = 0.0;
    outDist = sp.tuningAndProjOffY.x;

    float maxDist = max(sp.tuningAndProjOffY.x, 4.0);
    int baseSteps = int(clamp(sp.frameAndFlags.w, 8u, 24u));
    int kSteps = (roughness < 0.22) ? baseSteps : ((roughness < 0.38) ? min(baseSteps, 14) : min(baseSteps, 10));
    int kBisect = (roughness < 0.08) ? 4 : ((roughness < 0.22) ? 3 : 2);

    float3 Vrec = normalize(-centerView);
    float ndvRec = max(dot(viewN, Vrec), 0.12);
    float3 P0 = centerView * (1.0 - min(0.004, 0.001 / ndvRec)) + viewN * max(0.006, -centerView.z * 0.0008);
    if (P0.z >= -0.05) return false;

    float rayLen = maxDist;
    if (viewDir.z > 1e-4) {
        float tNear = (-0.08 - P0.z) / viewDir.z;
        if (tNear <= 0.03) return false;
        rayLen = min(rayLen, tNear);
    }
    float3 P1 = P0 + viewDir * rayLen;
    float2 uv0 = specProjectToUv(sp, P0);
    float2 uv1 = specProjectToUv(sp, P1);
    float2 duv = uv1 - uv0;
    float duvLen = length(duv);
    if (duvLen < 1e-5) return false;

    // Allow camera-facing smooth mirror rays to reach valid on-screen foreground/ceiling/floor reflections;
    // rougher glossy rays keep tighter camera-facing UV bounds to preserve fast Bistro SSR cost.
    float maxUv = (roughness < 0.14) ? lerp(0.92, 0.52, smoothstep(0.18, 0.80, viewDir.z))
                                     : lerp(0.82, 0.18, smoothstep(0.0, 0.30, viewDir.z));
    float tClip = min(1.0, maxUv / duvLen);
    if (abs(duv.x) > 1e-6) {
        float tx = duv.x > 0.0 ? (0.998 - uv0.x) / duv.x : (0.002 - uv0.x) / duv.x;
        tClip = min(tClip, max(tx, 0.0));
    }
    if (abs(duv.y) > 1e-6) {
        float ty = duv.y > 0.0 ? (0.998 - uv0.y) / duv.y : (0.002 - uv0.y) / duv.y;
        tClip = min(tClip, max(ty, 0.0));
    }
    if (tClip <= 0.002) return false;

    float invZ0 = 1.0 / (-P0.z);
    float invZ1 = 1.0 / (-P1.z);
    float2 uvEnd = uv0 + duv * tClip;
    float invZEnd = lerp(invZ0, invZ1, tClip);
    float thickRel = clamp(sp.tuningAndProjOffY.y, 0.03, 0.20);

    float prevS = 0.0;
    bool prevBehind = false;
    int2 lastPx = startPx;
    int2 ext = int2(sp.extentAndHalf.xy);

    [loop]
    for (int step = 1; step <= kSteps; ++step) {
        float u = (float(step) - 0.5 + 0.5 * stepJitter) / float(kSteps);
        float s = u * u;
        float2 uv = lerp(uv0, uvEnd, s);
        int2 px = int2(uv * float2(ext));
        if (px.x < 0 || px.y < 0 || px.x >= ext.x || px.y >= ext.y || all(px == lastPx)) {
            prevS = s;
            continue;
        }
        lastPx = px;
        float d = sceneDepth.Load(int3(px, 0));
        if (d >= 1.0) {
            prevBehind = false;
            prevS = s;
            continue;
        }
        float sceneZ = specViewDepth(sp, d);
        float rayZ = 1.0 / max(lerp(invZ0, invZEnd, s), 1e-6);
        float gap = rayZ - sceneZ;
        if (gap < 0.0) {
            prevBehind = false;
            prevS = s;
            continue;
        }

        float prevRayZ = 1.0 / max(lerp(invZ0, invZEnd, prevS), 1e-6);
        float forwardDz = max(rayZ - prevRayZ, 0.0);
        float distThickScale = lerp(0.35, 1.0, saturate(s * 6.0));
        float fineThick = clamp(sceneZ * thickRel * distThickScale, 0.025, 0.85);
        float coarseThick = fineThick + forwardDz * 1.15;
        if (gap > coarseThick) {
            prevBehind = true;
            prevS = s;
            continue;
        }
        if (prevBehind) {
            // Re-entry past a foreground silhouette (e.g. box in front of wall): require tight thickness and front-facing donor.
            if (gap > fineThick) {
                prevS = s;
                continue;
            }
            float3 dN = decodeOctahedralNormal(sceneShading.Load(int3(px, 0)).xy);
            if (!all(isfinite(dN)) || dot(specWorldToView(sp, dN), -viewDir) <= 0.05) {
                prevS = s;
                continue;
            }
            prevBehind = false;
        }

        float lo = prevS;
        float hi = s;
        int2 hitPx = px;
        float hitSceneZ = sceneZ;
        float hitRayZ = rayZ;
        float2 hitUv = uv;
        for (int b = 0; b < kBisect; ++b) {
            float mid = 0.5 * (lo + hi);
            float2 mUv = lerp(uv0, uvEnd, mid);
            int2 mPx = int2(mUv * float2(ext));
            if (mPx.x >= 0 && mPx.y >= 0 && mPx.x < ext.x && mPx.y < ext.y) {
                float md = sceneDepth.Load(int3(mPx, 0));
                if (md < 1.0) {
                    float mSceneZ = specViewDepth(sp, md);
                    float mRayZ = 1.0 / max(lerp(invZ0, invZEnd, mid), 1e-6);
                    if (mRayZ - mSceneZ >= 0.0) {
                        hi = mid;
                        hitPx = mPx;
                        hitSceneZ = mSceneZ;
                        hitRayZ = mRayZ;
                        hitUv = mUv;
                    } else {
                        lo = mid;
                    }
                } else {
                    lo = mid;
                }
            }
        }
        float refinedThick = clamp(hitSceneZ * thickRel * lerp(0.35, 1.0, saturate(hi * 6.0)), 0.025, 0.85);
        if (hitRayZ - hitSceneZ > refinedThick) {
            prevBehind = true;
            prevS = s;
            continue;
        }

        float3 donorPos = specViewPos(sp, hitPx, hitSceneZ);
        float hitDist = length(donorPos - centerView);
        if (hitDist < 0.02 || hitDist > maxDist * 1.1) break;
        if (scenePayload.Load(int3(hitPx, 0)).a == 0.0) break;

        float3 hitColor;
        if (!fetchSsrDonor(sp, hitPx, donorPos, maxVal, hitColor)) break;

        float distFade = 1.0 - smoothstep(maxDist * 0.80, maxDist, hitDist);
        // Spec 0366 R2: fade camera-facing glossy SSR smoothly into world cache before maxUv truncation.
        float camFade = lerp(1.0, 1.0 - smoothstep(0.12, 0.55, viewDir.z), smoothstep(0.08, 0.18, roughness));
        outRad = hitColor;
        outConf = specEdgeFade(hitUv) * distFade * camFade;
        outDist = hitDist;
        return outConf > 0.01;
    }
    return false;
}

float3 computeSafeRomaOrigin(WorldProbeParams wp, float3 worldPos, float3 worldN) {
    uint n = max(wp.romaInfo.x, 1u);
    uint wpc = max(wp.romaInfo.y, 1u);
    float3 center = wp.volumeCenterAndHalf.xyz;
    float3 halfExtents = wp.volumeHalfExtentsAndBeta.x > 0.0 ? wp.volumeHalfExtentsAndBeta.xyz
                                                             : float3(wp.volumeCenterAndHalf.w);
    float3 cellSize = (2.0 * halfExtents) / float(n);
    float h = max(dot(abs(worldN), cellSize), 1e-3);
    int3 tmpV;
    // Prefer 0.95h (> 0.5*sqrt(3)*h conservative voxel shell half-diagonal) so curved mirrors never self-hit,
    // falling back to 0.55h when a close contact surface occupies 0.95h..1.35h.
    float offs[4] = { 0.95 * h, 1.35 * h, 0.55 * h, 1.75 * h };
    [unroll]
    for (int i = 0; i < 4; ++i) {
        float3 cand = worldPos + worldN * offs[i];
        if (!bomPointToVoxel(bomWords, cand, center, halfExtents, n, wpc, tmpV)) {
            return cand;
        }
    }
    return worldPos + worldN * (1.35 * h);
}

// Direct Far 64^3 WorldProbe directional fallback returning float4(radiance, confidence).
float4 evaluateSpecFarFallback(WorldProbeParams farParams, uint farSlotOffset, float3 rayOrigin, float3 dir,
                               float3 nearCenter, float3 nearHalfExtents) {
    int3 dims = int3(farParams.gridDimsAndTotal.xyz);
    if (dims.x <= 1 || dims.y <= 1 || dims.z <= 1) return float4(0.0);

    float3 safeDir = float3(
        abs(dir.x) > 1e-6 ? dir.x : (dir.x >= 0.0 ? 1e-6 : -1e-6),
        abs(dir.y) > 1e-6 ? dir.y : (dir.y >= 0.0 ? 1e-6 : -1e-6),
        abs(dir.z) > 1e-6 ? dir.z : (dir.z >= 0.0 ? 1e-6 : -1e-6));
    float3 invDir = 1.0 / safeDir;
    float3 tMax3 = max((nearCenter - nearHalfExtents - rayOrigin) * invDir,
                       (nearCenter + nearHalfExtents - rayOrigin) * invDir);
    float tExit = min(tMax3.x, min(tMax3.y, tMax3.z));
    float3 exitPos = rayOrigin + dir * max(tExit - 0.5, 0.0);

    float spacing = max(farParams.gridOriginAndSpacing.w, 1e-4);
    float3 gridCoord = (exitPos - farParams.gridOriginAndSpacing.xyz) / spacing;
    float3 maxGrid = float3(dims - 1);
    float3 over = max(max(-gridCoord, gridCoord - maxGrid), float3(0.0));
    float domainFade = saturate(1.0 - max(max(over.x, max(over.y, over.z)) - 0.5, 0.0) / 1.5);
    if (domainFade <= 0.0) return float4(0.0);

    int3 cell = clamp(int3(round(gridCoord)), int3(0), dims - 1);
    uint slotIdx = farSlotOffset + uint(cell.x + dims.x * (cell.y + dims.y * cell.z));
    if ((asuint(prevWorldSlots[slotIdx].posAndFlags.w) & 3u) != 3u) {
        int3 altCell = clamp(int3(round((rayOrigin - farParams.gridOriginAndSpacing.xyz) / spacing)), int3(0), dims - 1);
        slotIdx = farSlotOffset + uint(altCell.x + dims.x * (altCell.y + dims.y * altCell.z));
        if ((asuint(prevWorldSlots[slotIdx].posAndFlags.w) & 3u) != 3u) return float4(0.0);
    }

    int2 ic = clamp(int2(floor(octEncode(dir) * 6.0)), int2(0), int2(5));
    float4 irrAndConf = unpackHalf4(prevWorldSlots[slotIdx].irradiance[uint(ic.y * 6 + ic.x)]);
    float conf = saturate(irrAndConf.a * domainFade);
    return float4(max(irrAndConf.rgb, float3(0.0)) / kRomaPi, conf);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID) {
    SpecularGiParams sp = specParamsBuf[0];
    uint halfW = sp.extentAndHalf.z;
    uint halfH = sp.extentAndHalf.w;
    bool inBounds = (tid.x < halfW && tid.y < halfH);
    uint outIdx = inBounds ? (tid.y * halfW + tid.x) : 0u;
    float outVar = 0.0;

    uint frameIdx = sp.frameAndFlags.x;
    uint flags = sp.frameAndFlags.z;
    int2 ext = int2(sp.extentAndHalf.xy);
    float maxRough = sp.viewRow1AndMaxRough.w;

    bool activePixel = false;
    int2 fullPx = int2(0, 0);
    float roughness = 1.0;
    float viewZ = 0.0;
    float3 worldN = float3(0.0, 1.0, 0.0);

    if (inBounds) {
        // Probe base full-res pixel first: rough surfaces skip depth/payload/history work cleanly.
        int scale = specTraceScale(flags);
        int2 basePx = min(int2(tid.xy) * scale, ext - 1);
        float baseRough = sceneShading.Load(int3(basePx, 0)).z;
        int2 jitterOff = specTraceSubpixelOffset(baseRough, frameIdx, scale);
        fullPx = min(int2(tid.xy) * scale + jitterOff, ext - 1);
        int3 addr = int3(fullPx, 0);

        float4 shading = sceneShading.Load(addr);
        roughness = clamp(shading.z, 0.0, 1.0);
        if (roughness <= maxRough) {
            float hwDepth = sceneDepth.Load(addr);
            float matClass = baseDeferredMaterialClass(scenePayload.Load(addr).a);
            bool validMat = (matClass == 1.0 || matClass == 2.0 || matClass == 4.0);
            if (hwDepth < 1.0 && validMat) {
                viewZ = specViewDepth(sp, hwDepth);
                if (isfinite(viewZ) && viewZ > 0.0 && viewZ <= 65000.0) {
                    worldN = decodeOctahedralNormal(shading.xy);
                    if (all(isfinite(worldN)) && dot(worldN, worldN) >= 0.5) {
                        activePixel = true;
                    }
                }
            }
        }
        if (!activePixel) {
            currSpecHistory[outIdx] = uint2(0u, 0u);
        }
    }

    if (activePixel) {
    float3 viewPos = specViewPos(sp, fullPx, viewZ);
    float3 worldRel = specViewToWorld(sp, viewPos);
    float3 worldPos = sp.camPosAndProjOffX.xyz + worldRel;
    float3 worldV = normalize(-worldRel);
    float3 viewN = normalize(specWorldToView(sp, worldN));

    float constOverride = sp.viewRow2AndOverride.w;
    float3 currRad = float3(0.0);
    float currConf = 0.0;
    float currHitDist = sp.tuningAndProjOffY.x;
    uint currHitSrc = kSpecHitSky;
    float3 worldR = reflect(-worldV, worldN);

    if (constOverride >= 0.0) {
        currRad = float3(constOverride);
        currConf = 1.0;
        currHitDist = 4.0;
        currHitSrc = kSpecHitRoma;
    } else {
        float2 xi = specHashR2(tid.xy, frameIdx);
        worldR = sampleGgxVndfWorld(worldN, worldV, roughness, xi);
        float3 viewR = normalize(specWorldToView(sp, worldR));
        float maxVal = sp.tuningAndProjOffY.w / max(sp.viewRow0AndExposure.w, 1e-3);

        // 1. Roughness-adaptive SSR for smooth/glossy surfaces (smooth handoff across roughness 0.38..0.50).
        float ssrRoughGate = 1.0 - smoothstep(0.38, 0.50, roughness);
        float3 ssrRad = float3(0.0);
        float ssrConf = 0.0;
        float ssrDist = sp.tuningAndProjOffY.x;
        if (ssrRoughGate > 0.02) {
            float stepJitter = (roughness < 0.12) ? 0.0 : (frac(xi.x * 1.6180339 + xi.y * 2.7182818) - 0.5);
            if (traceScreenSpaceSpecular(sp, fullPx, viewPos, viewN, viewR, roughness, maxVal, stepJitter,
                                         ssrRad, ssrConf, ssrDist)) {
                ssrConf *= ssrRoughGate;
            }
        }

        // 2. O(4-word) ROMA-2Z Near 128^3 + Far 64^3 WorldProbe fallback on SSR miss / screen edge / glossy surfaces.
        float3 worldRad = float3(0.0);
        float worldConf = 0.0;
        float worldDist = sp.tuningAndProjOffY.x;
        uint worldSrc = kSpecHitSky;
        bool hasSurfaceCache = (flags & kSpecFlagHasSurfaceCache) != 0u;
        if (ssrConf < 0.99 && hasSurfaceCache) {
            WorldProbeParams wp = worldParamsBuf[0];
            uint n = max(wp.romaInfo.x, 1u);
            uint wpc = max(wp.romaInfo.y, 1u);
            float3 nearCenter = wp.volumeCenterAndHalf.xyz;
            float3 nearHalf = wp.volumeHalfExtentsAndBeta.x > 0.0 ? wp.volumeHalfExtentsAndBeta.xyz
                                                                  : float3(wp.volumeCenterAndHalf.w);
            float3 safeOrigin = computeSafeRomaOrigin(wp, worldPos, worldN);

            bool nearResolved = false;
            bool hasHitVoxel = false;
            int3 hitVoxel = int3(0, 0, 0);
            float hitT = 0.0;

            // Spec 0366 R1 (documented perf fallback for <=106% Bistro trace parity): roughness-adaptive bounded BOM-DDA
            // (<0.26: 96 steps; 0.26..0.40: 32 steps with ROMA continuation on MaxSteps).
            float3 cellSize = (2.0 * nearHalf) / float(n);
            float cellH = max(max(cellSize.x, cellSize.y), cellSize.z);
            if (roughness < 0.40) {
                uint ddaSteps = (roughness < 0.26) ? 96u : 32u;
                RomaTraceHit ddaHit = traceBomDdaBounded(bomWords, nearCenter, nearHalf, n, wpc,
                                                         safeOrigin, worldR, ddaSteps);
                // Skip immediate curved-surface self-voxel hits on smooth/mirror surfaces.
                if (roughness < 0.26 && ddaHit.status == kTraceHit && ddaHit.tWorld < 1.6 * cellH &&
                    wp.surfaceCacheInfo.x > 0u) {
                    float3 selfHitN;
                    float4 selfProbe = lookupSurfaceCacheVoxelWithNormal(bomWords, columnOffsets, surfaceStatic,
                                                                         surfaceLitRadiance, ddaHit.cell, n, wpc,
                                                                         wp.surfaceCacheInfo.x, worldR, selfHitN);
                    bool isSelfShell = (dot(selfHitN, -worldR) < -0.15) ||
                                       (ddaHit.tWorld < 1.35 * cellH && dot(selfHitN, worldN) > 0.35);
                    if (selfProbe.a > 0.01 && isSelfShell) {
                        float3 skipOrig = safeOrigin + worldR * (ddaHit.tWorld + 0.75 * cellH);
                        RomaTraceHit retryHit = traceBomDdaBounded(bomWords, nearCenter, nearHalf, n, wpc,
                                                                   skipOrig, worldR, 72u);
                        if (retryHit.status == kTraceHit) {
                            float prevT = ddaHit.tWorld;
                            ddaHit = retryHit;
                            ddaHit.tWorld += prevT + 0.75 * cellH;
                        } else if (retryHit.status == kTraceEscape || retryHit.status == kTraceOutside) {
                            ddaHit = retryHit;
                        }
                    }
                }
                if (ddaHit.status == kTraceHit) {
                    hitVoxel = ddaHit.cell;
                    hitT = ddaHit.tWorld;
                    hasHitVoxel = true;
                    nearResolved = true;
                } else if (ddaHit.status == kTraceEscape || ddaHit.status == kTraceOutside) {
                    nearResolved = true;
                }
            }

            if (!nearResolved) {
                // Pick best-aligned of the 16 ROMA-2Z axes (32 signed directions) for O(4-word) bit-scan traversal.
                uint bestAxis = 0u;
                int bestSign = 1;
                float bestDot = -1.0;
                [unroll]
                for (uint a = 0u; a < 16u; ++a) {
                    float d = dot(worldR, axes[a].wAndDw.xyz);
                    float ad = abs(d);
                    if (ad > bestDot) {
                        bestDot = ad;
                        bestAxis = a;
                        bestSign = (d >= 0.0) ? 1 : -1;
                    }
                }
                RomaAxisGpu axis = axes[bestAxis];
                RomaTraceHit hit = traceRomaAxis(romaWords, axis, bestAxis, n, wpc, safeOrigin, bestSign);
                if (hit.status == kTraceHit) {
                    float halfN = 0.5 * float(n);
                    float3 aPos = axis.centerAndHalf.xyz +
                                  axis.uAndDu.xyz * ((float(hit.cell.x) + 0.5 - halfN) * axis.uAndDu.w) +
                                  axis.vAndDv.xyz * ((float(hit.cell.y) + 0.5 - halfN) * axis.vAndDv.w) +
                                  axis.wAndDw.xyz * ((float(hit.cell.z) + 0.5 - halfN) * axis.wAndDw.w);
                    float3 step2Z = axis.wAndDw.xyz * (0.25 * axis.wAndDw.w * float(bestSign));
                    if (bomPointToVoxel(bomWords, aPos - step2Z, nearCenter, nearHalf, n, wpc, hitVoxel) ||
                        bomPointToVoxel(bomWords, aPos + step2Z, nearCenter, nearHalf, n, wpc, hitVoxel) ||
                        bomPointToVoxel(bomWords, aPos, nearCenter, nearHalf, n, wpc, hitVoxel)) {
                        hitT = hit.tWorld;
                        hasHitVoxel = true;
                    }
                }
            }

            // Unified Surface Cache lookup with cone-adaptive coplanar tangent filtering on BOM-DDA hits.
            if (hasHitVoxel && wp.surfaceCacheInfo.x > 0u) {
                float3 hitN;
                float4 s = lookupSurfaceCacheVoxelWithNormal(bomWords, columnOffsets, surfaceStatic, surfaceLitRadiance,
                                                             hitVoxel, n, wpc, wp.surfaceCacheInfo.x, worldR, hitN);
                if (s.a > 0.01) {
                    float3 filtRad = s.rgb;
                    // On smooth mirror oblique 90-degree box-corner voxels (-0.55..-0.15), try front-facing neighbors.
                    float hitFacing = dot(hitN, -worldR);
                    if (roughness < 0.10 && hitFacing < -0.15 && hitFacing > -0.55) {
                        float3 recSum = float3(0.0);
                        float recW = 0.0;
                        int3 cOffs[6] = { int3(1,0,0), int3(-1,0,0), int3(0,1,0), int3(0,-1,0), int3(0,0,1), int3(0,0,-1) };
                        [unroll]
                        for (int ci = 0; ci < 6; ++ci) {
                            float3 cn;
                            float4 cs = lookupSurfaceCacheVoxelWithNormal(bomWords, columnOffsets, surfaceStatic,
                                                                          surfaceLitRadiance, hitVoxel + cOffs[ci],
                                                                          n, wpc, wp.surfaceCacheInfo.x, worldR, cn);
                            if (cs.a > 0.01 && dot(cn, -worldR) >= -0.10) {
                                recSum += cs.rgb * cs.a;
                                recW += cs.a;
                            }
                        }
                        if (recW > 1e-4) filtRad = recSum / recW;
                    }
                    if (nearResolved && roughness < 0.40 && all(isfinite(hitN)) && dot(hitN, hitN) > 0.5 &&
                        hitFacing >= -0.15) {
                        float3 hitPos = safeOrigin + worldR * hitT;
                        float3 g = (hitPos - (nearCenter - nearHalf)) / cellSize - 0.5;
                        float3 absN = abs(hitN);
                        int3 axisA, axisB;
                        float dA, dB;
                        if (absN.x >= absN.y && absN.x >= absN.z) {
                            axisA = int3(0, 1, 0); axisB = int3(0, 0, 1);
                            dA = g.y - float(hitVoxel.y); dB = g.z - float(hitVoxel.z);
                        } else if (absN.y >= absN.z) {
                            axisA = int3(1, 0, 0); axisB = int3(0, 0, 1);
                            dA = g.x - float(hitVoxel.x); dB = g.z - float(hitVoxel.z);
                        } else {
                            axisA = int3(1, 0, 0); axisB = int3(0, 1, 0);
                            dA = g.x - float(hitVoxel.x); dB = g.y - float(hitVoxel.y);
                        }
                        if (roughness >= 0.12) {
                            // Cone-radius 4-tap coplanar prefilter suppresses single-voxel variance on brushed/glossy reflectors.
                            int stepV = clamp(int(round(hitT * roughness * 0.45 / max(cellH, 1e-3))), 1, 4);
                            float3 sumR = s.rgb * 1.4;
                            float sumW = 1.4;
                            int3 offs[4] = { axisA * stepV, -axisA * stepV, axisB * stepV, -axisB * stepV };
                            [unroll]
                            for (int tap = 0; tap < 4; ++tap) {
                                float3 nbN;
                                float4 nbS = lookupSurfaceCacheVoxelWithNormal(bomWords, columnOffsets, surfaceStatic,
                                                                               surfaceLitRadiance, hitVoxel + offs[tap],
                                                                               n, wpc, wp.surfaceCacheInfo.x, worldR, nbN);
                                if (nbS.a > 0.01 && dot(nbN, hitN) > 0.70) {
                                    sumR += nbS.rgb * nbS.a;
                                    sumW += nbS.a;
                                }
                            }
                            if (sumW > 1e-5) filtRad = sumR / sumW;
                        } else {
                            int sA = (dA >= 0.0) ? 1 : -1;
                            int sB = (dB >= 0.0) ? 1 : -1;
                            float wA = clamp(abs(dA), 0.0, 0.5);
                            float wB = clamp(abs(dB), 0.0, 0.5);
                            float w00 = (1.0 - wA) * (1.0 - wB);
                            float3 sumR = s.rgb * w00;
                            float sumW = w00;
                            for (int tap = 1; tap < 4; ++tap) {
                                int3 nbV = hitVoxel + ((tap & 1) != 0 ? axisA * sA : int3(0)) +
                                                      ((tap & 2) != 0 ? axisB * sB : int3(0));
                                float tw = ((tap & 1) != 0 ? wA : (1.0 - wA)) * ((tap & 2) != 0 ? wB : (1.0 - wB));
                                if (tw <= 1e-4) continue;
                                float3 nbN;
                                float4 nbS = lookupSurfaceCacheVoxelWithNormal(bomWords, columnOffsets, surfaceStatic,
                                                                               surfaceLitRadiance, nbV, n, wpc,
                                                                               wp.surfaceCacheInfo.x, worldR, nbN);
                                if (nbS.a > 0.01 && dot(nbN, hitN) > 0.70) {
                                    sumR += nbS.rgb * (tw * nbS.a);
                                    sumW += tw * nbS.a;
                                }
                            }
                            if (sumW > 1e-5) filtRad = sumR / sumW;
                        }
                    }
                    worldRad = specClampRadianceHsv(filtRad, maxVal);
                    worldConf = saturate(s.a);
                    worldDist = max(hitT, 0.05);
                    worldSrc = kSpecHitRoma;
                }
            }

            if (worldSrc == kSpecHitSky && (flags & kSpecFlagHasFarCascade) != 0u) {
                // Far 64^3 WorldProbe continuation for glossy horizontal/ground-facing reflections (preserves sky IBL).
                float farGate = smoothstep(0.16, 0.42, roughness) * (1.0 - smoothstep(0.20, 0.55, worldR.y));
                if (farGate > 0.02) {
                    float4 farS = evaluateSpecFarFallback(worldParamsBuf[1], wp.gridDimsAndTotal.w, safeOrigin,
                                                          worldR, nearCenter, nearHalf);
                    if (farS.a > 0.05) {
                        worldRad = specClampRadianceHsv(farS.rgb, maxVal);
                        worldConf = saturate(farS.a * farGate * 0.85);
                        worldDist = max(wp.volumeCenterAndHalf.w, 8.0);
                        worldSrc = kSpecHitFar;
                    }
                }
            }
            if (worldSrc == kSpecHitSky && (wp.surfaceCacheInfo.w & kWorldProbeFlagHasFarField) != 0u) {
                float ffEsc = 1.0;
                float3 ffRad = evaluateFarFieldRayEscape(worldParamsBuf, prevWorldSlots, safeOrigin, worldR,
                                                         float3(0.0), ffEsc);
                float ffOcc = saturate(1.0 - ffEsc);
                if (ffOcc > 0.05) {
                    worldRad = specClampRadianceHsv(ffRad, maxVal);
                    worldConf = saturate(ffOcc * 0.85);
                    worldDist = max(wp.volumeCenterAndHalf.w * 2.0, 24.0);
                    worldSrc = kSpecHitFar;
                }
            }
            // Indoor / black-sky scenes: escaped rays see true black rather than leaking studio sky IBL cubemaps.
            if (worldSrc == kSpecHitSky && (flags & kSpecFlagHasSkyEnv) == 0u && nearResolved) {
                worldRad = float3(0.0);
                worldConf = 1.0;
                worldDist = max(wp.volumeCenterAndHalf.w, 8.0);
            }
        }

        if (ssrConf >= 0.99) {
            currRad = ssrRad;
            currConf = 1.0;
            currHitDist = ssrDist;
            currHitSrc = kSpecHitSsr;
        } else if (ssrConf > 0.01 && worldConf > 0.01) {
            float totalW = ssrConf + (1.0 - ssrConf) * worldConf;
            currRad = (ssrRad * ssrConf + worldRad * ((1.0 - ssrConf) * worldConf)) / max(totalW, 1e-5);
            currConf = saturate(totalW);
            currHitDist = lerp(worldDist, ssrDist, ssrConf);
            currHitSrc = (ssrConf >= 0.5) ? kSpecHitSsr : worldSrc;
        } else if (ssrConf > 0.01) {
            currRad = ssrRad;
            currConf = ssrConf;
            currHitDist = ssrDist;
            currHitSrc = kSpecHitSsr;
        } else if (worldConf > 0.01) {
            currRad = worldRad;
            currConf = worldConf;
            currHitDist = worldDist;
            currHitSrc = worldSrc;
        }
    }

    // 3. Parallax-aware virtual-hit bilinear temporal reprojection + Welford EMA variance (Spec 0335 / ADR 0369).
    float3 outRad = currRad;
    float outConf = currConf;
    float outDist = currHitDist;
    uint outAge = (currConf > 0.01) ? 1u : 0u;
    uint outSrc = currHitSrc;
    float currLumInit = dot(currRad, float3(0.2126, 0.7152, 0.0722));
    outVar = (currConf > 0.01) ? (currLumInit * currLumInit * 0.25 + 0.05) : 0.0;

    bool allowHistory = ((flags & kSpecFlagHistoryValid) != 0u) && ((flags & kSpecFlagResetHistory) == 0u) &&
                        (constOverride < 0.0);
    if (allowHistory) {
        float2 surfMv = float2(-4.0, -4.0);
        bool surfDynamic = false;
        if ((flags & kSpecFlagHasMotionVectors) != 0u) {
            surfMv = motionVectors.Load(int3(fullPx, 0));
            surfDynamic = isfinite(surfMv.x) && isfinite(surfMv.y) && (surfMv.x > -2.5);
        }

        float virtMix = 1.0 - smoothstep(0.06, 0.35, roughness);
        float3 reprojVirt = worldPos - worldV * (clamp(currHitDist, 0.05, 64.0) * virtMix);
        bool foundPrev = false;
        UnpackedSpecSample prev;
        prev.radiance = float3(0.0);
        prev.hitDist = 0.0;
        prev.confidence = 0.0;
        prev.age = 0u;
        prev.hitSource = kSpecHitSky;
        float prevVar = 0.0;

        if (surfDynamic) {
            float2 surfUv = (float2(fullPx) + 0.5) / float2(sp.extentAndHalf.xy);
            foundPrev = fetchSpecHistorySample(halfW, halfH, surfUv - surfMv, roughness, currHitDist, currHitSrc,
                                               prev, prevVar);
        } else {
            for (int attempt = 0; attempt < 2; ++attempt) {
                float3 rpWorld = (attempt == 0) ? reprojVirt : worldPos;
                float4 prevClip = mul(sp.prevViewProj, float4(rpWorld, 1.0));
                if (all(isfinite(prevClip)) && prevClip.w > 0.05 && prevClip.z >= 0.0 && prevClip.z < prevClip.w) {
                    float2 prevUv = (prevClip.xy / prevClip.w) * 0.5 + 0.5;
                    if (fetchSpecHistorySample(halfW, halfH, prevUv, roughness, currHitDist, currHitSrc,
                                               prev, prevVar)) {
                        foundPrev = true;
                        break;
                    }
                }
                if (virtMix < 0.01) break;
            }
        }

        if (foundPrev) {
            bool dynLight = (flags & kSpecFlagDynamicLighting) != 0u;
            uint maxAge = dynLight ? 10u : 48u;
            uint nextAge = min(prev.age + 1u, maxAge);
            float minAlpha = lerp(0.18, 0.035, smoothstep(0.05, 0.28, roughness));
            if (surfDynamic) minAlpha = max(minAlpha, 0.16);
            if (dynLight) minAlpha = max(minAlpha, 0.24);
            // Boost alpha on luminance or chroma jumps for smooth reflectors, moving surfaces, or dynamic lights.
            if (roughness < 0.14 || surfDynamic || dynLight) {
                float3 diffC = abs(currRad - prev.radiance);
                float maxDiff = max(diffC.r, max(diffC.g, diffC.b));
                float maxRef = max(max(currRad.r, max(currRad.g, currRad.b)),
                                   max(prev.radiance.r, max(prev.radiance.g, prev.radiance.b)));
                if (maxDiff / max(maxRef, 0.15) > 0.55) minAlpha = max(minAlpha, 0.45);
            }
            float alpha = max(1.0 / float(nextAge), minAlpha);
            if (currConf > 0.01) {
                float3 blendRad = currRad;
                float prevLum = dot(prev.radiance, float3(0.2126, 0.7152, 0.0722));
                if (roughness >= 0.12 && prev.age >= 4u && !dynLight) {
                    float currLum = dot(currRad, float3(0.2126, 0.7152, 0.0722));
                    float maxLum = prevLum * 2.4 + 0.30;
                    // Spec 0366 R3: tighten steady-state GGX tail firefly clamping using Welford std-dev.
                    if (roughness >= 0.14 && prev.age >= 6u && !surfDynamic) {
                        float prevSigma = sqrt(max(prevVar, 0.0));
                        maxLum = min(maxLum, prevLum + max(3.0 * prevSigma, 0.35 * prevLum + 0.12));
                    }
                    if (currLum > maxLum && currLum > 1e-5) {
                        float excess = currLum - maxLum;
                        float compLum = maxLum + excess / (1.0 + excess / max(maxLum, 0.1));
                        blendRad *= (compLum / currLum);
                    }
                }
                float blendLum = dot(blendRad, float3(0.2126, 0.7152, 0.0722));
                float diffL = blendLum - prevLum;
                float alphaVar = max(alpha, 0.15);
                outVar = (1.0 - alphaVar) * (prevVar + alphaVar * diffL * diffL);
                outRad = lerp(prev.radiance, blendRad, alpha);
                outConf = lerp(prev.confidence, currConf, alpha);
                outDist = lerp(prev.hitDist, currHitDist, alpha);
                outAge = nextAge;
            } else {
                outRad = prev.radiance;
                outConf = lerp(prev.confidence, 0.0, max(alpha, 0.12));
                outDist = prev.hitDist;
                outAge = nextAge;
                outSrc = prev.hitSource;
                outVar = prevVar;
            }
        }
    }

    if (!all(isfinite(outRad))) {
        outRad = float3(0.0);
        outConf = 0.0;
        outVar = 0.0;
    }
    currSpecHistory[outIdx] = packSpecSample(outRad, outDist, outConf, outAge, outSrc);
    }  // activePixel

    // Race-free 8x8 LDS horizontal pair-pack store for 16-bit Welford luminance variance (ADR 0369 D1).
    uint localLinear = gtid.y * 8u + gtid.x;
    gHalfVar[localLinear] = encodeSpecVarianceHalf16(outVar);
    GroupMemoryBarrierWithGroupSync();
    if ((gtid.x & 1u) == 0u && inBounds) {
        uint oddHalf = ((tid.x + 1u) < halfW) ? gHalfVar[localLinear + 1u] : 0u;
        currVarianceBuf[tid.y * specVarianceStrideUints(halfW) + (tid.x >> 1u)] =
            gHalfVar[localLinear] | (oddHalf << 16u);
    }
}

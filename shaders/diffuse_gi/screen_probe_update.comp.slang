#include "../deferred_opaque_probe/records.slang"
#include "roma_common.slang"
#include "roma_trace.slang"
#if !WORLD_PROBE_SURFACE_CACHE
#include "surface_radiance_cornell.slang"
#endif

[[vk::binding(0, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(1, 0)]] Sampler2D<float4> sceneShading;
[[vk::binding(2, 0)]] Sampler2D<float4> scenePayload;

#if WORLD_PROBE_SURFACE_CACHE
[[vk::binding(3, 0)]] SamplerCube skyEnvCube;
[[vk::binding(4, 0)]] StructuredBuffer<WorldProbeParams> worldParamsBuf;
[[vk::binding(5, 0)]] StructuredBuffer<ScreenProbeParams> screenParamsBuf;
[[vk::binding(6, 0)]] StructuredBuffer<RomaAxisGpu> axes;
[[vk::binding(7, 0)]] StructuredBuffer<uint> bomWords;
[[vk::binding(8, 0)]] StructuredBuffer<uint> romaWords;
[[vk::binding(9, 0)]] StructuredBuffer<uint> columnOffsets;
[[vk::binding(10, 0)]] StructuredBuffer<SurfaceVoxelStatic> surfaceStatic;
[[vk::binding(11, 0)]] StructuredBuffer<uint> surfaceLitRadiance;
[[vk::binding(12, 0)]] StructuredBuffer<ScreenProbeAnchor> prevAnchors;
[[vk::binding(13, 0)]] RWStructuredBuffer<ScreenProbeAnchor> currAnchors;
[[vk::binding(14, 0)]] StructuredBuffer<WorldProbeSlot> prevWorldSlots;
#else
[[vk::binding(3, 0)]] StructuredBuffer<WorldProbeParams> worldParamsBuf;
[[vk::binding(4, 0)]] StructuredBuffer<ScreenProbeParams> screenParamsBuf;
[[vk::binding(5, 0)]] StructuredBuffer<RomaAxisGpu> axes;
[[vk::binding(6, 0)]] StructuredBuffer<uint> romaWords;
[[vk::binding(7, 0)]] StructuredBuffer<CornellRectGpu> surfaceRects;
[[vk::binding(8, 0)]] StructuredBuffer<uint2> surfaceAtlas;
[[vk::binding(9, 0)]] StructuredBuffer<ScreenProbeAnchor> prevAnchors;
[[vk::binding(10, 0)]] RWStructuredBuffer<ScreenProbeAnchor> currAnchors;
#endif

groupshared float4 gAnchorPosAndDepth;
groupshared float4 gAnchorNormalAndClass;
groupshared float4 gRayOriginAndConf;
groupshared uint gAnchorValidAndOffset;
groupshared float4 gRayRadAndWeight[16];
groupshared float gRayTotalWeight[16];
#if WORLD_PROBE_SURFACE_CACHE
groupshared float3 gAxisW[16];  // ROMA axis directions for kTraceMaxSteps directional continuation
groupshared float4 gSupplementRomaIrrAndFlag;  // rgb = ROMA currIrr, w = 1 if run 16-ray cosine BOM-DDA
groupshared uint gPrevStickyMeta;              // bits[0..2] = prevCooldown, bit 8 = highVar
#endif

bool isValidScreenReceiver(float hwDepth, float materialClass, float metallic, float viewDepth) {
    float baseClass = baseDeferredMaterialClass(materialClass);
    bool standard = baseClass == 1.0 || baseClass == 2.0 || baseClass == 4.0;
    return hwDepth < 1.0 && standard && metallic <= 0.95 && isfinite(viewDepth) && viewDepth > 0.0 &&
           viewDepth <= 65000.0;
}

#if WORLD_PROBE_SURFACE_CACHE
bool reconstructWorldPosFromPixel(ScreenProbeParams sp, int2 px, int2 extent,
                                  out float3 outPos, out float outDepth) {
    outPos = float3(0.0);
    outDepth = 0.0;
    if (px.x < 0 || px.y < 0 || px.x >= extent.x || px.y >= extent.y) return false;
    float hwDepth = sceneDepth.Load(int3(px, 0));
    if (hwDepth >= 1.0) return false;
    float depth = sp.projection.w / (hwDepth + sp.projection.z);
    if (!isfinite(depth) || depth <= 0.0 || depth > 65000.0) return false;
    float2 ndc = (float2(px) + 0.5) / float2(extent) * 2.0 - 1.0;
    float3 viewPos = float3((ndc + sp.projectionOffsetAndPad.xy) * sp.projection.xy, -1.0) * depth;
    outPos = sp.camWorldPosAndBias.xyz + mul(transpose((float3x3)sp.viewMatrix), viewPos);
    outDepth = depth;
    return true;
}

// Spec 0278 / ADR 0315 D2: 4-tap min-gradient depth geometric normal (0 extra GBuffer RT).
float3 reconstructGeometricNormalFromDepth(ScreenProbeParams sp, int2 px, int2 extent,
                                           float3 centerPos, float centerDepth, float3 shadingN) {
    float maxDz = max(0.05 * centerDepth, 0.02);
    float3 posL, posR, posU, posD;
    float dL, dR, dU, dD;
    bool okL = reconstructWorldPosFromPixel(sp, px + int2(-1, 0), extent, posL, dL) && abs(dL - centerDepth) <= maxDz;
    bool okR = reconstructWorldPosFromPixel(sp, px + int2(1, 0), extent, posR, dR) && abs(dR - centerDepth) <= maxDz;
    bool okU = reconstructWorldPosFromPixel(sp, px + int2(0, -1), extent, posU, dU) && abs(dU - centerDepth) <= maxDz;
    bool okD = reconstructWorldPosFromPixel(sp, px + int2(0, 1), extent, posD, dD) && abs(dD - centerDepth) <= maxDz;
    if ((!okL && !okR) || (!okU && !okD)) return shadingN;

    float3 dx = (okR && (!okL || abs(dR - centerDepth) <= abs(dL - centerDepth))) ? (posR - centerPos)
                                                                                  : (centerPos - posL);
    float3 dy = (okD && (!okU || abs(dD - centerDepth) <= abs(dU - centerDepth))) ? (posD - centerPos)
                                                                                  : (centerPos - posU);
    float3 c = cross(dx, dy);
    float len2 = dot(c, c);
    if (!isfinite(len2) || len2 < 1e-12) return shadingN;
    float3 geoN = c * rsqrt(len2);
    if (dot(geoN, shadingN) < 0.0) geoN = -geoN;
    return (dot(geoN, shadingN) >= 0.35) ? geoN : shadingN;
}

// BOM-checked safe origin stepping along geometric normal: clears receiver shell without jumping past thin walls.
float4 computeSafeSurfaceOrigin(WorldProbeParams wp, float3 anchorPos, float3 geoN, float maxBias) {
    uint n = max(wp.romaInfo.x, 1u);
    uint wpc = max(wp.romaInfo.y, 1u);
    float3 center = wp.volumeCenterAndHalf.xyz;
    float3 halfExtents = wp.volumeHalfExtentsAndBeta.x > 0.0 ? wp.volumeHalfExtentsAndBeta.xyz
                                                             : float3(wp.volumeCenterAndHalf.w);
    float3 cellSize = (2.0 * halfExtents) / float(n);
    float h = max(dot(abs(geoN), cellSize), 1e-3);
    float cap = max(maxBias, 0.5 * h);

    float offs[4] = {
        min(0.35 * h, cap),
        min(0.70 * h, cap),
        min(1.05 * h, cap),
        min(1.45 * h, cap),
    };
    bool occ[4];
    int3 tmpVoxel;
    [unroll]
    for (int i = 0; i < 4; ++i) {
        occ[i] = bomPointToVoxel(bomWords, anchorPos + geoN * offs[i], center, halfExtents, n, wpc, tmpVoxel);
    }

    // Prefer 1.05h clearance when space is open; stop at first free gap before an adjacent thin obstacle.
    float chosen = min(0.5 * h, cap);
    float conf = 0.0;  // Spec 0382 / ADR 0410: buried static origins defer via coverage = 0.
    if (!occ[1] && !occ[2]) {
        chosen = offs[2];
        conf = 1.0;
    } else if (!occ[1]) {
        chosen = offs[1];
        conf = 0.9;
    } else if (!occ[0]) {
        chosen = offs[0];
        conf = 0.85;
    } else if (!occ[2]) {
        chosen = offs[2];
        conf = 1.0;
    } else if (!occ[3]) {
        chosen = offs[3];
        conf = 1.0;
    }
    return float4(anchorPos + geoN * chosen, conf);
}

// Spec 0280 / ADR 0317 D1: R2 temporally-jittered 4x4 stratified cosine-weighted hemisphere direction.
float3 sampleStratifiedCosineDir(float3 n, uint stratumIdx, uint tileX, uint tileY, uint frameIdx) {
    float3 up = abs(n.y) < 0.999 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 t = normalize(cross(up, n));
    float3 b = cross(n, t);

    uint h = (tileX * 73856093u) ^ (tileY * 19349663u);
    h = (h ^ (h >> 16u)) * 0x45d9f3bu;
    h = h ^ (h >> 16u);
    float2 baseJitter = float2(float(h & 0xFFFFu), float((h >> 16u) & 0xFFFFu)) * (1.0 / 65536.0);
    float2 jitter = frac(baseJitter + float(frameIdx) * float2(0.7548776662, 0.5698402909));

    float2 u = (float2(float(stratumIdx & 3u), float(stratumIdx >> 2u)) + jitter) * 0.25;
    float r = sqrt(saturate(u.x));
    float phi = (2.0 * kRomaPi) * u.y;
    float3 localD = float3(r * cos(phi), r * sin(phi), sqrt(max(1.0 - u.x, 0.0)));
    return normalize(t * localD.x + b * localD.y + n * localD.z);
}
#endif

[shader("compute")]
[numthreads(16, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 localId : SV_GroupThreadID) {
    ScreenProbeParams sp = screenParamsBuf[0];
    uint tileX = groupId.x;
    uint tileY = groupId.y;
    if (tileX >= sp.screenAndTiles.z || tileY >= sp.screenAndTiles.w) return;
    uint tileIdx = tileY * sp.screenAndTiles.z + tileX;
    uint tid = localId.x;

    // 1. Thread 0 selects one real surface pixel closest to tile center (never averages depths).
    if (tid == 0u) {
        gAnchorPosAndDepth = float4(0.0);
        gAnchorNormalAndClass = float4(0.0);
        gRayOriginAndConf = float4(0.0, 0.0, 0.0, 1.0);
        gAnchorValidAndOffset = 0u;

        static const int2 kOffsets[13] = {
            int2(8, 8),  int2(6, 8),  int2(10, 8), int2(8, 6),  int2(8, 10),
            int2(4, 4),  int2(12, 4), int2(4, 12), int2(12, 12),
            int2(2, 8),  int2(14, 8), int2(8, 2),  int2(8, 14),
        };
        int2 tileOrigin = int2(tileX * 16u, tileY * 16u);
        int2 extent = int2(sp.screenAndTiles.xy);

        for (int k = 0; k < 13; ++k) {
            int2 px = min(tileOrigin + kOffsets[k], extent - 1);
            int3 addr = int3(px, 0);
            float hwDepth = sceneDepth.Load(addr);
            if (hwDepth >= 1.0) continue;
            float depth = sp.projection.w / (hwDepth + sp.projection.z);
            float4 shading = sceneShading.Load(addr);
            float matClass = scenePayload.Load(addr).a;
            if (!isValidScreenReceiver(hwDepth, matClass, shading.w, depth)) continue;
            float3 worldN = decodeOctahedralNormal(shading.xy);
            if (!all(isfinite(worldN)) || dot(worldN, worldN) < 0.5) continue;

            float2 ndc = (float2(px) + 0.5) / float2(extent) * 2.0 - 1.0;
            float3 viewPos = float3((ndc + sp.projectionOffsetAndPad.xy) * sp.projection.xy, -1.0) * depth;
            float3 relWorld = mul(transpose((float3x3)sp.viewMatrix), viewPos);
            float3 worldPos = sp.camWorldPosAndBias.xyz + relWorld;

            float3 anchorN = worldN;
#if WORLD_PROBE_SURFACE_CACHE
            float3 geoN = reconstructGeometricNormalFromDepth(sp, px, extent, worldPos, depth, worldN);
            if (dot(geoN, worldN) >= 0.5) anchorN = geoN;
            gRayOriginAndConf = (sp.temporalAndFilter.w >= 0.0)
                ? float4(worldPos + anchorN * sp.camWorldPosAndBias.w, 1.0)
                : computeSafeSurfaceOrigin(worldParamsBuf[0], worldPos, geoN, sp.camWorldPosAndBias.w);
#else
            gRayOriginAndConf = float4(worldPos + anchorN * sp.camWorldPosAndBias.w, 1.0);
#endif

            uint localOff = uint(px.x - tileOrigin.x) | (uint(px.y - tileOrigin.y) << 4u);
            gAnchorPosAndDepth = float4(worldPos, depth);
            gAnchorNormalAndClass = float4(anchorN, matClass);
            gAnchorValidAndOffset = 0x10000u | (localOff << 8u) | uint(matClass);
            break;
        }
    }

    GroupMemoryBarrierWithGroupSync();

    bool anchorValid = (gAnchorValidAndOffset & 0x10000u) != 0u;
    if (!anchorValid) {
        if (tid == 0u) {
            ScreenProbeAnchor emptyAnchor;
            emptyAnchor.worldPosAndDepth = float4(0.0);
            emptyAnchor.normalAndSurface = uint2(0u, 0u);
            emptyAnchor.irradianceAndConf = uint2(0u, 0u);
            emptyAnchor.lumMoments = uint2(0u, 0u);
            emptyAnchor.ageAndVersion = uint2(0u, sp.rayAndHistory.w);
            currAnchors[tileIdx] = emptyAnchor;
        }
        return;
    }

    // 2. All 16 threads trace outward-hemisphere ROMA rays (8 staggered checkerboard or 16 full).
    WorldProbeParams wp = worldParamsBuf[0];
    float3 anchorPos = gAnchorPosAndDepth.xyz;
    float3 anchorN = gAnchorNormalAndClass.xyz;
    float3 rayOrigin = gRayOriginAndConf.xyz;

    uint rayCount = sp.rayAndHistory.x;
    uint frameIdx = sp.rayAndHistory.y;
    uint parity = (frameIdx + ((tileX ^ tileY) & 1u)) & 1u;
    uint gridI = tid >> 2u;
    uint gridJ = tid & 3u;
    bool activeRay = (rayCount >= 16u) || (((gridI + gridJ) & 1u) == parity);
    float invInclusion = (rayCount >= 16u) ? 1.0 : 2.0;

    float3 rad = float3(0.0);
    float weight = 0.0;
    float totalW = 0.0;
#if WORLD_PROBE_SURFACE_CACHE
    gAxisW[tid] = axes[tid].wAndDw.xyz;
#endif

    if (activeRay) {
        RomaAxisGpu axis = axes[tid];
        int signDir = (dot(axis.wAndDw.xyz, anchorN) >= 0.0) ? 1 : -1;
        float3 dir = axis.wAndDw.xyz * float(signDir);
        float ndw = max(dot(anchorN, dir), 0.0);
        if (ndw > 0.0) {
            totalW = ndw * invInclusion;
            float constOverride = sp.temporalAndFilter.w;
            if (constOverride >= 0.0) {
                rad = float3(constOverride);
                weight = totalW;
            } else {
#if WORLD_PROBE_SURFACE_CACHE
                float3 halfExtents = wp.volumeHalfExtentsAndBeta.x > 0.0 ? wp.volumeHalfExtentsAndBeta.xyz
                                                                         : float3(axis.centerAndHalf.w);
                RomaTraceHit hit = (wp.surfaceCacheInfo.z != 0u)
                    ? traceBomDda(bomWords, axis.centerAndHalf.xyz, halfExtents, wp.romaInfo.x, wp.romaInfo.y,
                                  rayOrigin, dir)
                    : traceRomaAxis(romaWords, axis, tid, wp.romaInfo.x, wp.romaInfo.y, rayOrigin, signDir);
                if (hit.status == kTraceHit) {
                    float4 s = evaluateSurfaceCacheHit(wp, axis, hit, signDir, dir, bomWords, columnOffsets,
                                                       surfaceStatic, surfaceLitRadiance);
                    rad = s.rgb;
                    weight = totalW * saturate(s.a);
                } else if (hit.status == kTraceEscape) {
                    float3 skyRad = (wp.surfaceCacheInfo.y != 0u) ? max(skyEnvCube.SampleLevel(dir, 0.0).rgb, float3(0.0))
                                                                  : float3(0.0);
                    rad = ((wp.surfaceCacheInfo.w & 4u) != 0u)
                              ? evaluateNearToFarContinuationFast(prevWorldSlots, worldParamsBuf[1], wp.gridDimsAndTotal.w,
                                                                  rayOrigin, dir, axis.centerAndHalf.xyz, halfExtents, skyRad)
                              : skyRad;
                    weight = totalW;
                } else {
                    rad = float3(0.0);
                    weight = 0.0;
                }
#else
                RomaTraceHit hit = traceRomaAxis(romaWords, axis, tid, wp.romaInfo.x, wp.romaInfo.y,
                                                 rayOrigin, signDir);
                if (hit.status == kTraceHit) {
                    SurfaceRadianceSample s = evaluateCornellHitRadiance(
                        wp, surfaceRects, surfaceAtlas, rayOrigin, dir, hit.tWorld);
                    rad = s.radiance;
                    weight = totalW * saturate(s.confidence);
                } else if (hit.status == kTraceEscape) {
                    rad = float3(0.0);
                    weight = totalW;
                } else {
                    rad = float3(0.0);
                    weight = 0.0;
                }
#endif
            }
        }
    }

    gRayRadAndWeight[tid] = float4(rad, weight);
    gRayTotalWeight[tid] = totalW;

    GroupMemoryBarrierWithGroupSync();

    // 3. Thread 0 reduces ROMA irradiance, reprojects history, and decides workgroup-uniform cosine supplement.
    float3 histIrr = float3(0.0);
    float2 histLum = float2(0.0);
    float prevAge = 0.0;
    bool hasValidHist = false;
    float3 currIrr = float3(0.0);
    float coverage = 0.0;

    if (tid == 0u) {
        float3 sumRad = float3(0.0);
        float sumW = 0.0;
        float sumTotalW = 0.0;
#if WORLD_PROBE_SURFACE_CACHE
        float rayKnee = 1e30;
        uint nValid = 0u;
        float q75Lum = 0.0;
        float maxRayLum = 0.0;
        if (sp.temporalAndFilter.w < 0.0) {
            float lums[16];
            for (uint r = 0u; r < 16u; ++r) {
                if (gRayRadAndWeight[r].w > 1e-6) {
                    float l = dot(gRayRadAndWeight[r].rgb, float3(0.2126, 0.7152, 0.0722));
                    uint j = nValid;
                    while (j > 0u && lums[j - 1u] > l) {
                        lums[j] = lums[j - 1u];
                        --j;
                    }
                    lums[j] = l;
                    ++nValid;
                }
            }
            if (nValid >= 4u) {
                q75Lum = lums[(nValid * 3u) / 4u - 1u];
                maxRayLum = lums[nValid - 1u];
                rayKnee = max(q75Lum * 3.5, 0.75);
            }
        }
#endif
        for (uint r = 0u; r < 16u; ++r) {
            float3 rRad = gRayRadAndWeight[r].rgb;
            float rW = gRayRadAndWeight[r].w;
#if WORLD_PROBE_SURFACE_CACHE
            if (rW > 1e-6 && rayKnee < 1e20) {
                float rLum = dot(rRad, float3(0.2126, 0.7152, 0.0722));
                if (rLum > rayKnee) {
                    float excess = rLum - rayKnee;
                    float compLum = rayKnee + excess / (1.0 + excess / max(rayKnee, 1e-3));
                    rRad *= (compLum / rLum);
                }
            }
#endif
            sumRad += rRad * rW;
            sumW += rW;
            sumTotalW += gRayTotalWeight[r];
        }

        coverage = (sumTotalW > 1e-6 ? saturate(sumW / sumTotalW) : 0.0) * saturate(gRayOriginAndConf.w);
        currIrr = sumW > 1e-6 ? (kRomaPi * sumRad / sumW) : float3(0.0);
        if (!all(isfinite(currIrr))) {
            currIrr = float3(0.0);
            coverage = 0.0;
        }
        currIrr = max(currIrr, float3(0.0));

        uint prevSticky = 0u;
        bool allowHist = sp.rayAndHistory.z != 0u && sp.temporalAndFilter.x > 0.0 && sp.temporalAndFilter.w < 0.0;
        if (allowHist) {
            float4 prevClip = mul(sp.prevViewProj, float4(anchorPos, 1.0));
            if (all(isfinite(prevClip)) && prevClip.w > 1e-4 && prevClip.z >= 0.0 && prevClip.z <= prevClip.w) {
                float2 prevUv = (prevClip.xy / prevClip.w) * 0.5 + 0.5;
                if (all(prevUv >= 0.0) && all(prevUv <= 1.0)) {
                    float2 prevTileF = (prevUv * float2(sp.screenAndTiles.xy)) / 16.0 - 0.5;
                    int2 baseTile = int2(floor(prevTileF));
                    float2 frac = prevTileF - float2(baseTile);
                    int2 maxTile = int2(sp.screenAndTiles.zw) - 1;

                    float planeTol = max(sp.temporalAndFilter.y, 0.005 * gAnchorPosAndDepth.w);
                    float maxDisp = max(0.15, 0.04 * gAnchorPosAndDepth.w);
                    float normalCosMin = sp.temporalAndFilter.z;

                    float3 histIrrSum = float3(0.0);
                    float2 histLumSum = float2(0.0);
                    float histAgeSum = 0.0;
                    float histWeightSum = 0.0;

                    for (int dy = 0; dy <= 1; ++dy) {
                        for (int dx = 0; dx <= 1; ++dx) {
                            int2 pt = clamp(baseTile + int2(dx, dy), int2(0), maxTile);
                            uint prevIdx = uint(pt.y) * sp.screenAndTiles.z + uint(pt.x);
                            ScreenProbeAnchor prev = prevAnchors[prevIdx];
                            if ((prev.normalAndSurface.y & 0x10000u) == 0u) continue;
                            if (prev.ageAndVersion.y != sp.rayAndHistory.w) continue;
                            float3 prevN = unpackOctNormal16(prev.normalAndSurface.x);
                            if (dot(prevN, anchorN) < normalCosMin) continue;
                            float3 diff = anchorPos - prev.worldPosAndDepth.xyz;
                            if (abs(dot(diff, anchorN)) > planeTol) continue;
                            if (length(diff) > maxDisp) continue;

                            float bw = (dx == 0 ? (1.0 - frac.x) : frac.x) * (dy == 0 ? (1.0 - frac.y) : frac.y);
                            float4 prevIrr = unpackHalf4(prev.irradianceAndConf);
                            // Spec 0391 D4 (P2-4): allow recovery from preserved zero-support history (age > 0, conf == 0).
                            float histConf = (prevIrr.a > 1e-4) ? saturate(prevIrr.a)
                                                                : ((prev.ageAndVersion.x > 0u) ? 0.25 : 0.0);
                            float w = max(bw, 1e-3) * histConf;
                            histIrrSum += prevIrr.rgb * w;
                            histLumSum += unpackHalf2(prev.lumMoments.x) * w;
                            histAgeSum += float(prev.ageAndVersion.x) * w;
                            histWeightSum += w;
                            prevSticky = max(prevSticky, (prev.normalAndSurface.y >> 17u) & 7u);
                        }
                    }

                    if (histWeightSum > 1e-5) {
                        histIrr = histIrrSum / histWeightSum;
                        histLum = histLumSum / histWeightSum;
                        prevAge = histAgeSum / histWeightSum;
                        hasValidHist = true;
                    }
                }
            }
        }

#if WORLD_PROBE_SURFACE_CACHE
        bool highVar = (nValid >= 4u) && (maxRayLum > max(q75Lum * 2.5, 0.75));
        bool periodicProbe = ((tileX + tileY * 2u + frameIdx) & 3u) == 0u;
        bool runSupplement = (wp.surfaceCacheInfo.z == 0u) && (sp.temporalAndFilter.w < 0.0) &&
                             (gRayOriginAndConf.w > 0.01) && (rayCount >= 16u) &&
                             (highVar || (prevSticky > 0u) || periodicProbe);
        gSupplementRomaIrrAndFlag = float4(currIrr, runSupplement ? 1.0 : 0.0);
        gPrevStickyMeta = prevSticky | (highVar ? 0x100u : 0u);
#endif
    }

#if WORLD_PROBE_SURFACE_CACHE
    GroupMemoryBarrierWithGroupSync();

    // 3b. Spec 0280 / ADR 0317: workgroup-uniform 16-ray bounded stratified cosine BOM-DDA (maxSteps=64).
    if (gSupplementRomaIrrAndFlag.w > 0.5) {
        float3 dir = sampleStratifiedCosineDir(anchorN, tid, tileX, tileY, frameIdx);
        float3 halfExtents = wp.volumeHalfExtentsAndBeta.x > 0.0 ? wp.volumeHalfExtentsAndBeta.xyz
                                                                 : float3(wp.volumeCenterAndHalf.w);
        RomaTraceHit hit = traceBomDdaBounded(bomWords, wp.volumeCenterAndHalf.xyz, halfExtents,
                                              wp.romaInfo.x, wp.romaInfo.y, rayOrigin, dir, 64u);
        float3 sRad = float3(0.0);
        float sW = 0.0;
        // Spec 0377 / ADR 0407: past the 64-step bound, continue along the best-aligned ROMA axis (no isotropic backfill).
        bool romaCont = false;
        RomaAxisGpu contAxis = axes[0];
        int contSign = 1;
        RomaTraceHit contHit = hit;
        if (hit.status == kTraceMaxSteps) {
            uint bestAxis = 0u;
            float bestDot = -1.0;
            [unroll]
            for (uint a = 0u; a < 16u; ++a) {
                float d = dot(dir, gAxisW[a]);
                if (abs(d) > bestDot) {
                    bestDot = abs(d);
                    bestAxis = a;
                    contSign = (d >= 0.0) ? 1 : -1;
                }
            }
            contAxis = axes[bestAxis];
            contHit = traceRomaAxis(romaWords, contAxis, bestAxis, wp.romaInfo.x, wp.romaInfo.y,
                                    rayOrigin + dir * (hit.tWorld + 1e-4), contSign);
            romaCont = (contHit.status == kTraceHit);
            hit.status = romaCont ? kTraceHit : kTraceEscape;
        }
        if (hit.status == kTraceHit && (romaCont || !hit.originOccupied)) {
            float4 s = romaCont
                ? evaluateSurfaceCacheHit(wp, contAxis, contHit, contSign, dir, bomWords, columnOffsets,
                                          surfaceStatic, surfaceLitRadiance)
                : lookupSurfaceCacheVoxel(bomWords, columnOffsets, surfaceStatic, surfaceLitRadiance,
                                          hit.cell, wp.romaInfo.x, wp.romaInfo.y, wp.surfaceCacheInfo.x, dir);
            sRad = s.rgb;
            sW = saturate(s.a);
        } else if (hit.status == kTraceEscape) {
            float3 skyRad = (wp.surfaceCacheInfo.y != 0u) ? max(skyEnvCube.SampleLevel(dir, 0.0).rgb, float3(0.0))
                                                          : float3(0.0);
            sRad = ((wp.surfaceCacheInfo.w & 4u) != 0u)
                       ? evaluateNearToFarContinuationFast(prevWorldSlots, worldParamsBuf[1], wp.gridDimsAndTotal.w,
                                                           rayOrigin, dir, wp.volumeCenterAndHalf.xyz, halfExtents, skyRad)
                       : skyRad;
            sW = 1.0;
        }
        gRayRadAndWeight[tid] = float4(sRad, sW);
    }

    GroupMemoryBarrierWithGroupSync();
#endif

    // 4. Thread 0 finalizes cosine supplement (if run), blends temporal history, and stores 48 B anchor.
    if (tid == 0u) {
        uint stickyCooldown = 0u;
#if WORLD_PROBE_SURFACE_CACHE
        if (gSupplementRomaIrrAndFlag.w > 0.5) {
            float ddaLums[16];
            uint dValid = 0u;
            for (uint r = 0u; r < 16u; ++r) {
                if (gRayRadAndWeight[r].w > 1e-6) {
                    float l = dot(gRayRadAndWeight[r].rgb, float3(0.2126, 0.7152, 0.0722));
                    uint j = dValid;
                    while (j > 0u && ddaLums[j - 1u] > l) {
                        ddaLums[j] = ddaLums[j - 1u];
                        --j;
                    }
                    ddaLums[j] = l;
                    ++dValid;
                }
            }
            float ddaKnee = (dValid >= 4u) ? max(ddaLums[(dValid * 3u) / 4u - 1u] * 6.0, 2.0) : 1e30;
            float3 ddaSumRad = float3(0.0);
            float ddaSumW = 0.0;
            for (uint r = 0u; r < 16u; ++r) {
                float3 rRad = gRayRadAndWeight[r].rgb;
                float rW = gRayRadAndWeight[r].w;
                if (rW > 1e-6 && ddaKnee < 1e20) {
                    float rLum = dot(rRad, float3(0.2126, 0.7152, 0.0722));
                    if (rLum > ddaKnee) {
                        float excess = rLum - ddaKnee;
                        float compLum = ddaKnee + excess / (1.0 + excess / max(ddaKnee, 1e-3));
                        rRad *= (compLum / rLum);
                    }
                }
                ddaSumRad += rRad * rW;
                ddaSumW += rW;
            }
            bool highVar = (gPrevStickyMeta & 0x100u) != 0u;
            uint prevCd = gPrevStickyMeta & 7u;
            if (ddaSumW > 1e-6) {
                float3 ddaIrr = kRomaPi * ddaSumRad / ddaSumW;
                if (!all(isfinite(ddaIrr))) ddaIrr = float3(0.0);
                ddaIrr = max(ddaIrr, float3(0.0));
                float ddaCov = saturate(ddaSumW * (1.0 / 16.0)) * saturate(gRayOriginAndConf.w);

                float romaLum = dot(gSupplementRomaIrrAndFlag.rgb, float3(0.2126, 0.7152, 0.0722));
                float ddaLum = dot(ddaIrr, float3(0.2126, 0.7152, 0.0722));
                bool mismatch = abs(ddaLum - romaLum) > max(0.30 * romaLum, 0.15);
                stickyCooldown = (highVar || mismatch) ? 7u : (prevCd > 0u ? (prevCd - 1u) : 0u);

                currIrr = ddaIrr;
                coverage = ddaCov;
            } else {
                // Spec 0385 R5 (P1-6): zero-support supplement keeps valid ROMA estimate instead of overwriting black.
                stickyCooldown = highVar ? 7u : (prevCd > 0u ? (prevCd - 1u) : 0u);
            }
        }
#endif

        float3 finalIrr = currIrr;
        float finalConf = coverage;
        uint finalAge = (coverage > 1e-6) ? 1u : 0u;
        float currLum = dot(currIrr, float3(0.2126, 0.7152, 0.0722));
        float meanLum = currLum;
        float meanLumSq = currLum * currLum;

        if (hasValidHist) {
            if ((sp.temporalAndFilter.w < 0.0 && gRayOriginAndConf.w <= 0.01) || coverage <= 1e-6) {
                // Spec 0385 R5 / Spec 0391 D4 (P2-4): buried origin or zero-support frame preserves history
                // without advancing valid-sample age and withdraws weight (finalConf = 0 -> WorldProbe fallback).
                finalIrr = histIrr;
                meanLum = histLum.x;
                meanLumSq = histLum.y;
                finalAge = min(uint(round(prevAge)), 64u);
                finalConf = 0.0;
            } else {
#if WORLD_PROBE_SURFACE_CACHE
                if (prevAge >= 3.0 && currLum > 1e-5) {
                    float sigma = sqrt(max(histLum.y - histLum.x * histLum.x, 0.0));
                    float maxCurrLum = max(histLum.x + 3.0 * sigma + 0.15, histLum.x * 2.5 + 0.25);
                    if (currLum > maxCurrLum) {
                        currIrr *= (maxCurrLum / currLum);
                        currLum = maxCurrLum;
                    }
                }
#endif
                float maxHistW = saturate(sp.temporalAndFilter.x);
                float ageCap = prevAge / (prevAge + 1.0);
                float hHist = min(maxHistW, ageCap);
                finalIrr = lerp(currIrr, histIrr, hHist);
                meanLum = lerp(currLum, histLum.x, hHist);
                meanLumSq = lerp(currLum * currLum, histLum.y, hHist);
                finalAge = min(uint(round(prevAge)) + 1u, 64u);
                finalConf = max(coverage, 0.5);
            }
        }

        uint packedSurface = (gAnchorValidAndOffset & ~0xE0000u) | ((stickyCooldown & 7u) << 17u);
        ScreenProbeAnchor outAnchor;
        outAnchor.worldPosAndDepth = gAnchorPosAndDepth;
        outAnchor.normalAndSurface = uint2(packOctNormal16(anchorN), packedSurface);
        outAnchor.irradianceAndConf = packHalf4(float4(max(finalIrr, float3(0.0)), saturate(finalConf)));
        outAnchor.lumMoments = uint2(packHalf2(float2(meanLum, meanLumSq)), asuint(coverage));
        outAnchor.ageAndVersion = uint2(finalAge, sp.rayAndHistory.w);
        currAnchors[tileIdx] = outAnchor;
    }
}

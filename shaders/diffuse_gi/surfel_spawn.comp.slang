// Spec 0290 / ADR 0326: Blue-noise under-covered multi-surface Surfel spawning (<= 1 per 16x16 tile per frame).
#include "../deferred_opaque_probe/records.slang"
#include "surfel_common.slang"
#include "roma_trace.slang"

[[vk::binding(0, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(1, 0)]] Sampler2D<float4> sceneShading;
[[vk::binding(2, 0)]] Sampler2D<float4> scenePayload;
[[vk::binding(3, 0)]] StructuredBuffer<WorldProbeParams> worldParamsBuf;
[[vk::binding(4, 0)]] StructuredBuffer<SurfelParams> surfelParamsBuf;
[[vk::binding(5, 0)]] StructuredBuffer<uint> bomWords;
[[vk::binding(6, 0)]] StructuredBuffer<uint> surfelTileIndex;
[[vk::binding(7, 0)]] RWStructuredBuffer<SurfelGpu> surfelPool;
[[vk::binding(8, 0)]] RWStructuredBuffer<uint> surfelMeta;
[[vk::binding(9, 0)]] RWStructuredBuffer<uint2> surfelRawIrr;
[[vk::binding(10, 0)]] StructuredBuffer<SurfelDynamicBodyGpu> dynamicBodies;
[[vk::binding(11, 0)]] Sampler2D<float2> motionVectors;

groupshared uint gBestKey[64];
groupshared uint gBestIdx[64];
groupshared float4 gCandPosDepth[64];
groupshared float4 gCandGeoNRadius[64];
groupshared float4 gCandSeedIrrW[64];
groupshared uint gCandDynMotion[64];

bool isValidSurfelReceiver(float hwDepth, float materialClass, float metallic, float viewDepth) {
    float baseClass = baseDeferredMaterialClass(materialClass);
    bool standard = baseClass == 1.0 || baseClass == 2.0 || baseClass == 4.0;
    return hwDepth < 1.0 && standard && metallic <= 0.95 && isfinite(viewDepth) && viewDepth > 0.0 &&
           viewDepth <= 65000.0;
}

bool reconstructWorldPos(SurfelParams sp, int2 px, int2 extent, out float3 outPos, out float outDepth) {
    outPos = float3(0.0);
    outDepth = 0.0;
    if (px.x < 0 || px.y < 0 || px.x >= extent.x || px.y >= extent.y) return false;
    float hwDepth = sceneDepth.Load(int3(px, 0));
    if (hwDepth >= 1.0) return false;
    float depth = sp.projection.w / (hwDepth + sp.projection.z);
    if (!isfinite(depth) || depth <= 0.0 || depth > 65000.0) return false;
    float2 ndc = (float2(px) + 0.5) / float2(extent) * 2.0 - 1.0;
    float3 viewPos = float3((ndc + sp.projectionOffsetScale.xy) * sp.projection.xy, -1.0) * depth;
    outPos = sp.camWorldPosAndBias.xyz + mul(transpose((float3x3)sp.viewMatrix), viewPos);
    outDepth = depth;
    return true;
}

float3 reconstructGeoNormalAndEdge(SurfelParams sp, int2 px, int2 extent,
                                   float3 centerPos, float centerDepth, float3 shadingN,
                                   out bool outNearEdge) {
    float maxDz = max(0.05 * centerDepth, 0.02);
    float3 posL, posR, posU, posD;
    float dL, dR, dU, dD;
    bool okL = reconstructWorldPos(sp, px + int2(-1, 0), extent, posL, dL) && abs(dL - centerDepth) <= maxDz;
    bool okR = reconstructWorldPos(sp, px + int2(1, 0), extent, posR, dR) && abs(dR - centerDepth) <= maxDz;
    bool okU = reconstructWorldPos(sp, px + int2(0, -1), extent, posU, dU) && abs(dU - centerDepth) <= maxDz;
    bool okD = reconstructWorldPos(sp, px + int2(0, 1), extent, posD, dD) && abs(dD - centerDepth) <= maxDz;
    outNearEdge = !(okL && okR && okU && okD);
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

float4 computeSurfelSafeOrigin(WorldProbeParams wp, float3 anchorPos, float3 geoN, float maxBias,
                               bool isDynamicBody) {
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

    float chosen = min(0.5 * h, cap);
    float conf = 0.0;  // Spec 0382 / ADR 0410: buried static origins defer to WorldProbe instead of self-hitting at s=0.
    if (!isDynamicBody) {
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
    } else {
        float e1 = 2.0 * h;
        float e2 = 2.75 * h;
        bool occE1 = bomPointToVoxel(bomWords, anchorPos + geoN * e1, center, halfExtents, n, wpc, tmpVoxel);
        bool occE2 = bomPointToVoxel(bomWords, anchorPos + geoN * e2, center, halfExtents, n, wpc, tmpVoxel);
        if (!occ[1] && !occ[2] && !occ[3]) { chosen = offs[2]; conf = 1.0; }
        else if (occ[1] && !occ[2] && !occ[3]) { chosen = offs[2]; conf = 0.95; }
        else if (occ[2] && !occ[3] && !occE1) { chosen = offs[3]; conf = 0.95; }
        else if (occ[3] && !occE1 && !occE2) { chosen = e1; conf = 0.90; }
        else { chosen = offs[2]; conf = 0.0; }
    }
    return float4(anchorPos + geoN * chosen, conf);
}

uint blueNoiseTieBreak16(int2 px, uint frameIdx) {
    // R2 quasi-random interleaved hash for spatially uniform spawn tie-breaking.
    float2 p = float2(px) + float2(frameIdx * 17u, frameIdx * 31u);
    float v = frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
    return uint(clamp(v * 65535.0, 0.0, 65535.0));
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 localId : SV_GroupThreadID) {
    SurfelParams sp = surfelParamsBuf[0];
    uint tileX = groupId.x;
    uint tileY = groupId.y;
    if (tileX >= sp.screenAndTiles.z || tileY >= sp.screenAndTiles.w) return;
    if ((sp.frameAndFlags.w & 2u) != 0u) return;  // freezeSpawn diagnostic flag

    uint tid = localId.y * 8u + localId.x;
    uint frameIdx = sp.frameAndFlags.x;
    // 4-phase 2x2 staggering preserves blue-noise spacing & seeded smoothness on static scenes;
    // when dynamic rigid bodies are active, allow 2-phase checkerboard fast-fill strictly on uncovered holes (cov < 0.05).
    bool inQuadPhase = ((tileX & 1u) == (frameIdx & 1u)) && ((tileY & 1u) == ((frameIdx >> 1u) & 1u));
    bool hasMotionVectors = (sp.frameAndFlags.w & kSurfelFrameFlagHasMotionVectors) != 0u;
    bool hasDynamicBodies = asuint(sp.lifecycleAndCoverage.w) > 0u || hasMotionVectors;
    if (hasDynamicBodies) {
        if (((tileX + tileY) & 1u) != (frameIdx & 1u)) return;
    } else if (!inQuadPhase) {
        return;
    }

    // Workgroup-uniform per-tile cap stops sub-pixel clutter (foliage/bottles/railings) from saturating the pool.
    uint tileIdx = tileY * sp.screenAndTiles.z + tileX;
    uint tileOffset = surfelTileIndex[kSurfelIndexHeaderUints + tileIdx * 2u];
    uint tileCount = min(surfelTileIndex[kSurfelIndexHeaderUints + tileIdx * 2u + 1u] & 0x7FFFFFFFu, kSurfelMaxPerTile);
    if (tileCount >= 16u) return;

    int2 extent = int2(sp.screenAndTiles.xy);
    // Spec 0385 R4 (P1-5): decouple pixel jitter from tile phase bits so every tile visits all 256/256 pixels.
    uint jStep = hasDynamicBodies ? (frameIdx >> 1u) : (frameIdx >> 2u);
    int2 jitter = int2(int(jStep & 1u), int((jStep >> 1u) & 1u));
    int2 px = min(int2(tileX * 16u, tileY * 16u) + int2(localId.xy) * 2 + jitter, extent - 1);

    uint candKey = 0u;
    float3 worldPos = float3(0.0);
    float depth = 0.0;
    float3 geoN = float3(0.0, 1.0, 0.0);
    float worldRadius = 0.0;
    float3 seedIrr = float3(0.0);
    float seedW = 0.0;
    uint pixDynMotion = 0u;

    int3 addr = int3(px, 0);
    if (hasMotionVectors) {
        float2 mv = motionVectors.Load(addr);
        if (isfinite(mv.x) && isfinite(mv.y) && mv.x > -2.5) {
            pixDynMotion = 1u;
        }
    }
    float hwDepth = sceneDepth.Load(addr);
    if (hwDepth < 1.0) {
        depth = sp.projection.w / (hwDepth + sp.projection.z);
        float4 shading = sceneShading.Load(addr);
        float matClass = scenePayload.Load(addr).a;
        if (isValidSurfelReceiver(hwDepth, matClass, shading.w, depth)) {
            float3 worldN = decodeOctahedralNormal(shading.xy);
            if (all(isfinite(worldN)) && dot(worldN, worldN) >= 0.5) {
                float2 ndc = (float2(px) + 0.5) / float2(extent) * 2.0 - 1.0;
                float3 viewPos = float3((ndc + sp.projectionOffsetScale.xy) * sp.projection.xy, -1.0) * depth;
                worldPos = sp.camWorldPosAndBias.xyz + mul(transpose((float3x3)sp.viewMatrix), viewPos);

                WorldProbeParams wp = worldParamsBuf[0];
                float3 nearCenter = wp.volumeCenterAndHalf.xyz;
                float3 nearHalf = (wp.volumeHalfExtentsAndBeta.x > 0.0) ? wp.volumeHalfExtentsAndBeta.xyz
                                                                        : float3(wp.volumeCenterAndHalf.w);
                bool insideNear = all(abs(worldPos - nearCenter) <= (nearHalf - float3(0.10)));
                if (insideNear) {
                    bool nearEdge = false;
                    geoN = reconstructGeoNormalAndEdge(sp, px, extent, worldPos, depth, worldN, nearEdge);

                    // Evaluate existing surfel coverage for this pixel using the tile's binned candidates.
                    uint listBase = surfelTileIndex[4];
                    uint maxEntries = surfelTileIndex[5];
                    uint pixLogZ = encodeSurfelLogDepth8(depth, false);
                    float cov = 0.0;
                    float3 seedSum = float3(0.0);
                    float seedWSum = 0.0;
                    if (tileOffset < maxEntries) {
                        uint safeCount = min(tileCount, maxEntries - tileOffset);
                        for (uint k = 0u; k < safeCount; ++k) {
                            uint entry = surfelTileIndex[listBase + tileOffset + k];
                            uint zMinQ = (entry >> 16u) & 0xFFu;
                            uint zMaxQ = (entry >> 24u) & 0xFFu;
                            if (pixLogZ < zMinQ || pixLogZ > zMaxQ) continue;
                            uint sid = entry & 0xFFFFu;
                            if (sid >= kSurfelMaxCount) continue;
                            SurfelGpu s = surfelPool[sid];
                            float r = s.posAndRadius.w;
                            if (r <= 0.0) continue;
                            float3 d = worldPos - s.posAndRadius.xyz;
                            float d2 = dot(d, d);
                            if (d2 >= r * r) continue;
                            float3 sN = unpackOctNormal16(s.geomAndState.x);
                            float nDot = dot(geoN, sN);
                            if (nDot <= 0.70) continue;
                            float hSurf = dot(d, sN);
                            float hPix = dot(d, geoN);
                            float planeErr = max(abs(hSurf), abs(hPix));
                            float planeTol = max(0.25 * r, 0.03);
                            if (planeErr >= planeTol) continue;
                            float tang2 = max(d2 - hSurf * hSurf, 0.0);
                            float kern = saturate(1.0 - tang2 / max(r * r, 1e-6));
                            float planeW = smoothstep(planeTol, 0.25 * planeTol, planeErr);
                            float normW = smoothstep(0.70, 0.92, nDot);
                            float w = (kern * kern) * planeW * normW;
                            cov += w;
                            if (nDot > 0.80 && (s.geomAndState.y & kSurfelFlagHasValidIrr) != 0u &&
                                asuint(s.originAndPad.w) == sp.frameAndFlags.y) {
                                float4 nIrrRel = unpackHalf4(surfelRawIrr[sid]);
                                float nw = w * saturate(nIrrRel.a);
                                seedSum += nIrrRel.rgb * nw;
                                seedWSum += nw;
                            }
                        }
                    }
                    if (seedWSum > 1e-4) {
                        seedIrr = max(seedSum / seedWSum, float3(0.0));
                        seedW = seedWSum;
                    }

                    float spawnThreshold = max(sp.tuning.w, 0.15);
                    bool allowSpawn = inQuadPhase ? (cov < spawnThreshold) : (cov < 0.05);
                    if (allowSpawn && !(nearEdge && tileCount >= 10u && cov > 0.01)) {
                        bool buriedStatic = false;
                        if (sp.projectionOffsetScale.w < 0.0 && pixDynMotion == 0u) {
                            float4 probeOrig = computeSurfelSafeOrigin(wp, worldPos, geoN, sp.camWorldPosAndBias.w, false);
                            buriedStatic = (probeOrig.w <= 0.01);
                        }
                        bool rejectBuriedStatic = buriedStatic;
                        if (buriedStatic && hasDynamicBodies) {
                            // Spec 0385 R4 (P1-5): only admit buried candidates actually on or near a dynamic body.
                            uint maxDynSlot = min(asuint(sp.lifecycleAndCoverage.w), kSurfelMaxDynamicBodies);
                            bool nearMoved = false;
                            bool onOrNearDyn = (maxDynSlot > 0u) &&
                                               (findTightestDynamicBody(dynamicBodies, maxDynSlot, worldPos, geoN) > 0u ||
                                                isPointNearDynamicBody(dynamicBodies, maxDynSlot, worldPos, 0.95, false, nearMoved));
                            rejectBuriedStatic = !onOrNearDyn;
                        }
                        if (!rejectBuriedStatic) {
                            float tanHalfFovY = max(abs(sp.projection.y), 0.1);
                            float radiusPx = max(sp.tuning.x, 4.0);
                            float3 toCam = sp.camWorldPosAndBias.xyz - worldPos;
                            float camDist = max(length(toCam), 1e-3);
                            float ndv = clamp(abs(dot(geoN, toCam / camDist)), 0.35, 1.0);
                            float rBase = 2.0 * depth * tanHalfFovY * (radiusPx / max(float(extent.y), 1.0));
                            // Mild grazing footprint boost for fine high-res tiles so oblique walls stay hole-free.
                            rBase = min(rBase * rsqrt(ndv), max(rBase, 0.25));
                            if (nearEdge) rBase *= 0.65;
                            worldRadius = clamp(rBase, max(sp.tuning.y, 0.03), max(sp.tuning.z, 0.25));

                            uint deficit = buriedStatic ? 1u
                                                        : uint(clamp((1.0 - cov / spawnThreshold) * 65535.0, 1.0, 65535.0));
                            candKey = (deficit << 16u) | blueNoiseTieBreak16(px, frameIdx);
                        }
                    }
                }
            }
        }
    }

    gBestKey[tid] = candKey;
    gBestIdx[tid] = tid;
    gCandPosDepth[tid] = float4(worldPos, depth);
    gCandGeoNRadius[tid] = float4(geoN, worldRadius);
    gCandSeedIrrW[tid] = float4(seedIrr, seedW);
    gCandDynMotion[tid] = pixDynMotion;
    GroupMemoryBarrierWithGroupSync();

    for (uint stride = 32u; stride > 0u; stride >>= 1u) {
        if (tid < stride) {
            if (gBestKey[tid + stride] > gBestKey[tid]) {
                gBestKey[tid] = gBestKey[tid + stride];
                gBestIdx[tid] = gBestIdx[tid + stride];
            }
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (tid == 0u && gBestKey[0] > 0u) {
        uint availFree = surfelMeta[kMetaFreeSnapshot];
        uint maxSurfels = min(sp.poolAndBudget.x, kSurfelMaxCount);
        uint maxUpdates = min(sp.poolAndBudget.z, kSurfelMaxUpdates);
        uint priorityBudget = min(sp.poolAndBudget.w, maxUpdates);
        uint spawnBudget = priorityBudget / 2u;
        uint maxSpawn = min(availFree, spawnBudget);
        if (maxSpawn == 0u) return;
        uint allocIdx;
        InterlockedAdd(surfelMeta[kMetaAllocCursor], 1u, allocIdx);
        if (allocIdx < maxSpawn) {
            uint stackIdx = availFree - 1u - allocIdx;
            uint newId = surfelMeta[kMetaFreeStackBase + stackIdx];
            if (newId < maxSurfels) {
                uint win = gBestIdx[0];
                float3 wPos = gCandPosDepth[win].xyz;
                float3 wGeoN = normalize(gCandGeoNRadius[win].xyz);
                float wRad = gCandGeoNRadius[win].w;

                WorldProbeParams wp = worldParamsBuf[0];
                uint sceneGenLow8 = (sp.frameAndFlags.w >> 8u) & 0xFFu;
                uint maxDynSlot = min(asuint(sp.lifecycleAndCoverage.w), kSurfelMaxDynamicBodies);
                uint bodySlot = (maxDynSlot > 0u) ? findTightestDynamicBody(dynamicBodies, maxDynSlot, wPos, wGeoN) : 0u;
                bool nearDynMoved = false;
                bool nearDynStatic = (bodySlot == 0u && maxDynSlot > 0u) &&
                                     isPointNearDynamicBody(dynamicBodies, maxDynSlot, wPos, 0.95, false, nearDynMoved);
                if (bodySlot == 0u && gCandDynMotion[win] != 0u) nearDynStatic = true;
                float4 safeOrigin = (sp.projectionOffsetScale.w >= 0.0)
                    ? float4(wPos + wGeoN * sp.camWorldPosAndBias.w, 1.0)
                    : computeSurfelSafeOrigin(wp, wPos, wGeoN, sp.camWorldPosAndBias.w,
                                              (bodySlot > 0u) || nearDynStatic);

                uint highMetaBits = (sceneGenLow8 << 16u) | (bodySlot << 24u);
                uint nearDynBit = nearDynStatic ? kSurfelFlagNearDynamic : 0u;
                float4 winSeed = gCandSeedIrrW[win];
                bool useSeed = (safeOrigin.w > 0.01) && (winSeed.w >= 0.15) &&
                               (sp.projectionOffsetScale.w < 0.0) && all(isfinite(winSeed.rgb));
                SurfelGpu ns;
                ns.posAndRadius = float4(wPos, wRad);
                if (useSeed) {
                    float initRel = clamp(winSeed.w * 0.65, 0.25, 0.55);
                    uint2 packedSeed = packHalf4(float4(max(winSeed.rgb, float3(0.0)), initRel));
                    float sLum = dot(winSeed.rgb, float3(0.2126, 0.7152, 0.0722));
                    uint validBit = (winSeed.w >= 0.20) ? kSurfelFlagHasValidIrr : 0u;
                    // Omit kSurfelFlagDirty on seeded spawns: dedicated spawn queue still lights it this frame,
                    // while keeping smooth EMA & outlier clamping active so moving/uncovered surfaces never pop.
                    ns.geomAndState = uint4(
                        packOctNormal16(wGeoN),
                        kSurfelFlagActive | kSurfelFlagVisible | validBit | (1u << 8u) | nearDynBit | highMetaBits,
                        frameIdx,
                        frameIdx);
                    ns.irradianceAndStats = uint4(
                        packedSeed,
                        packHalf2(float2(sLum, sLum * sLum)),
                        packSurfelBentAndConf(wGeoN, 1.0, saturate(safeOrigin.w)));
                    ns.originAndPad = float4(safeOrigin.xyz, asfloat(sp.frameAndFlags.y));
                    surfelRawIrr[newId] = packedSeed;
                } else {
                    ns.geomAndState = uint4(
                        packOctNormal16(wGeoN),
                        kSurfelFlagActive | kSurfelFlagDirty | kSurfelFlagVisible | nearDynBit | highMetaBits,
                        frameIdx,
                        frameIdx);
                    ns.irradianceAndStats = uint4(0u, 0u, 0u, packSurfelBentAndConf(wGeoN, 1.0, saturate(safeOrigin.w)));
                    ns.originAndPad = float4(safeOrigin.xyz, asfloat(0u));
                    surfelRawIrr[newId] = uint2(0u, 0u);
                }
                surfelPool[newId] = ns;
                // Dedicated [0..spawnBudget) slot guarantees every newly spawned surfel is lit on the exact same frame.
                surfelMeta[kMetaUpdateQueueBase + allocIdx] = newId;

                uint dummySp;
                InterlockedAdd(surfelMeta[kMetaSpawnCount], 1u, dummySp);
                InterlockedAdd(surfelMeta[kMetaActiveCount], 1u, dummySp);
            } else {
                surfelMeta[kMetaUpdateQueueBase + allocIdx] = 0xFFFFFFFFu;
            }
        }
    }
}

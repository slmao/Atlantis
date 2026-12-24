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

groupshared uint gBestKey[64];
groupshared uint gBestIdx[64];
groupshared float4 gCandPosDepth[64];
groupshared float4 gCandGeoNRadius[64];

bool isValidSurfelReceiver(float hwDepth, float materialClass, float metallic, float viewDepth) {
    bool standard = materialClass == 1.0 || materialClass == 2.0 || materialClass == 4.0;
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

float4 computeSurfelSafeOrigin(WorldProbeParams wp, float3 anchorPos, float3 geoN, float maxBias) {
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
    float conf = 0.5;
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
    // 2D checkerboard spawn staggering prevents adjacent tiles from simultaneously double-spawning overlapping surfels.
    if (((tileX + tileY + frameIdx) & 1u) != 0u) return;
    int2 extent = int2(sp.screenAndTiles.xy);
    int2 jitter = int2(int(frameIdx & 1u), int((frameIdx >> 1u) & 1u));
    int2 px = min(int2(tileX * 16u, tileY * 16u) + int2(localId.xy) * 2 + jitter, extent - 1);

    uint candKey = 0u;
    float3 worldPos = float3(0.0);
    float depth = 0.0;
    float3 geoN = float3(0.0, 1.0, 0.0);
    float worldRadius = 0.0;

    int3 addr = int3(px, 0);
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
                    uint tileIdx = tileY * sp.screenAndTiles.z + tileX;
                    uint offset = surfelTileIndex[kSurfelIndexHeaderUints + tileIdx * 2u];
                    uint count = min(surfelTileIndex[kSurfelIndexHeaderUints + tileIdx * 2u + 1u] & 0x7FFFFFFFu,
                                     kSurfelMaxPerTile);
                    uint listBase = surfelTileIndex[4];
                    uint maxEntries = surfelTileIndex[5];
                    float cov = 0.0;
                    if (offset < maxEntries) {
                        uint safeCount = min(count, maxEntries - offset);
                        for (uint k = 0u; k < safeCount; ++k) {
                            uint sid = surfelTileIndex[listBase + offset + k];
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
                            cov += (kern * kern) * planeW * normW;
                        }
                    }

                    float spawnThreshold = max(sp.tuning.w, 0.15);
                    if (cov < spawnThreshold) {
                        float tanHalfFovY = max(abs(sp.projection.y), 0.1);
                        float radiusPx = max(sp.tuning.x, 4.0);
                        float rBase = 2.0 * depth * tanHalfFovY * (radiusPx / max(float(extent.y), 1.0));
                        if (nearEdge) rBase *= 0.65;
                        worldRadius = clamp(rBase, max(sp.tuning.y, 0.03), max(sp.tuning.z, 0.25));

                        uint deficit = uint(clamp((1.0 - cov / spawnThreshold) * 65535.0, 1.0, 65535.0));
                        candKey = (deficit << 16u) | blueNoiseTieBreak16(px, frameIdx);
                    }
                }
            }
        }
    }

    gBestKey[tid] = candKey;
    gBestIdx[tid] = tid;
    gCandPosDepth[tid] = float4(worldPos, depth);
    gCandGeoNRadius[tid] = float4(geoN, worldRadius);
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
        uint allocIdx;
        InterlockedAdd(surfelMeta[kMetaAllocCursor], 1u, allocIdx);
        if (allocIdx < availFree) {
            uint stackIdx = availFree - 1u - allocIdx;
            uint newId = surfelMeta[kMetaFreeStackBase + stackIdx];
            if (newId < maxSurfels) {
                uint win = gBestIdx[0];
                float3 wPos = gCandPosDepth[win].xyz;
                float3 wGeoN = normalize(gCandGeoNRadius[win].xyz);
                float wRad = gCandGeoNRadius[win].w;

                WorldProbeParams wp = worldParamsBuf[0];
                float4 safeOrigin = (sp.projectionOffsetScale.w >= 0.0)
                    ? float4(wPos + wGeoN * sp.camWorldPosAndBias.w, 1.0)
                    : computeSurfelSafeOrigin(wp, wPos, wGeoN, sp.camWorldPosAndBias.w);

                uint sceneGenLow8 = (sp.frameAndFlags.w >> 8u) & 0xFFu;
                SurfelGpu ns;
                ns.posAndRadius = float4(wPos, wRad);
                ns.geomAndState = uint4(
                    packOctNormal16(wGeoN),
                    kSurfelFlagActive | kSurfelFlagDirty | kSurfelFlagVisible | (sceneGenLow8 << 16u),
                    frameIdx,
                    frameIdx);
                ns.irradianceAndStats = uint4(0u, 0u, 0u, packHalf2(float2(0.0, saturate(safeOrigin.w))));
                ns.originAndPad = float4(safeOrigin.xyz, asfloat(0u));
                surfelPool[newId] = ns;

                uint dummySp;
                InterlockedAdd(surfelMeta[kMetaSpawnCount], 1u, dummySp);
                InterlockedAdd(surfelMeta[kMetaActiveCount], 1u, dummySp);

                // Enqueue for same-frame lighting (Priority 0).
                uint maxUpdates = min(sp.poolAndBudget.z, kSurfelMaxUpdates);
                uint priorityBudget = min(sp.poolAndBudget.w, maxUpdates);
                if (priorityBudget > 0u) {
                    uint qSlot;
                    InterlockedAdd(surfelMeta[kMetaUpdatePriorityCount], 1u, qSlot);
                    if (qSlot < priorityBudget) {
                        surfelMeta[kMetaUpdateQueueBase + qSlot] = newId;
                    }
                }
            }
        }
    }
}

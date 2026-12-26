// Spec 0290 / ADR 0326: Surfel lifecycle maintenance, dynamic BOM recycling, tile counting & update queueing.
#include "surfel_common.slang"
#include "roma_trace.slang"

[[vk::binding(0, 0)]] StructuredBuffer<WorldProbeParams> worldParamsBuf;
[[vk::binding(1, 0)]] StructuredBuffer<SurfelParams> surfelParamsBuf;
[[vk::binding(2, 0)]] StructuredBuffer<uint> bomWords;
[[vk::binding(3, 0)]] RWStructuredBuffer<SurfelGpu> surfelPool;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> surfelMeta;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> surfelTileScratch;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    SurfelParams sp = surfelParamsBuf[0];
    uint rawIdx = tid.x;
    uint maxSurfels = min(sp.poolAndBudget.x, kSurfelMaxCount);
    if (rawIdx >= maxSurfels) return;

    uint flags = sp.frameAndFlags.w;
    bool resetPool = (flags & 1u) != 0u;
    uint sceneGenLow8 = (flags >> 8u) & 0xFFu;
    uint frameIdx = sp.frameAndFlags.x;
    uint nearRev = sp.frameAndFlags.z;

    if (resetPool) {
        SurfelGpu emptyS;
        emptyS.posAndRadius = float4(0.0);
        emptyS.geomAndState = uint4(0u);
        emptyS.irradianceAndStats = uint4(0u);
        emptyS.originAndPad = float4(0.0);
        surfelPool[rawIdx] = emptyS;
        surfelMeta[kMetaFreeStackBase + rawIdx] = maxSurfels - 1u - rawIdx;
        if (rawIdx == 0u) {
            surfelMeta[kMetaFreeTop] = maxSurfels;
            surfelMeta[kMetaFreeSnapshot] = maxSurfels;
            surfelMeta[kMetaLastNearRev] = nearRev;
            surfelMeta[kMetaLastSceneGen] = sceneGenLow8;
        }
        return;
    }

    // Workgroup-coalesced Van der Corput bit-reversal XOR bijection over 64-surfel blocks:
    // spreads any active prefix uniformly across GPU dispatch order and rotates first-in-line round-robin.
    uint id = rawIdx;
    if (maxSurfels == kSurfelMaxCount) {
        uint permGroup = (reversebits(rawIdx >> 6u) >> 23u) ^ (frameIdx & 511u);
        uint permLane = ((rawIdx & 63u) + frameIdx * 17u + ((frameIdx >> 2u) << 4u)) & 63u;
        id = (permGroup << 6u) | permLane;
    } else if (maxSurfels > 0u) {
        id = (rawIdx + frameIdx * 4099u) % maxSurfels;
    }

    bool bomRevChanged = (surfelMeta[kMetaLastNearRev] != nearRev);

    SurfelGpu s = surfelPool[id];
    uint state = s.geomAndState.y;
    if (s.posAndRadius.w <= 0.0 || (state & kSurfelFlagActive) == 0u) return;

    WorldProbeParams wp = worldParamsBuf[0];
    float3 nearCenter = wp.volumeCenterAndHalf.xyz;
    float3 nearHalf = (wp.volumeHalfExtentsAndBeta.x > 0.0) ? wp.volumeHalfExtentsAndBeta.xyz
                                                            : float3(wp.volumeCenterAndHalf.w);
    uint freeSnap = surfelMeta[kMetaFreeSnapshot];
    bool highPressure = freeSnap < (maxSurfels / 5u);
    bool criticalPressure = freeSnap < (maxSurfels / 20u);
    uint maxOffscreen = criticalPressure
                            ? 6u
                            : uint(max(highPressure ? sp.lifecycleAndCoverage.y : sp.lifecycleAndCoverage.x, 4.0));

    uint sSceneGen = (state >> 16u) & 0xFFu;
    bool outOfVolume = any(abs(s.posAndRadius.xyz - nearCenter) > (nearHalf - float3(0.05)));
    uint ageSinceVisible = (frameIdx >= s.geomAndState.z) ? (frameIdx - s.geomAndState.z) : 0u;
    bool expired = ageSinceVisible > maxOffscreen;
    bool floating = false;
    bool litVerChanged = (asuint(s.originAndPad.w) != sp.frameAndFlags.y);
    bool needsUpdate = (state & kSurfelFlagDirty) != 0u || litVerChanged;

    if (!outOfVolume && !expired && bomRevChanged) {
        // Verify backing geometry still exists in updated BOM; recycle floating surfels immediately.
        uint n = max(wp.romaInfo.x, 1u);
        uint wpc = max(wp.romaInfo.y, 1u);
        float3 cellSize = (2.0 * nearHalf) / float(n);
        float3 geoN = unpackOctNormal16(s.geomAndState.x);
        float h = max(dot(abs(geoN), cellSize), 1e-3);
        int3 tmpV;
        bool occAt = bomPointToVoxel(bomWords, s.posAndRadius.xyz, nearCenter, nearHalf, n, wpc, tmpV);
        bool occBack = bomPointToVoxel(bomWords, s.posAndRadius.xyz - geoN * (0.65 * h), nearCenter, nearHalf, n, wpc, tmpV);
        bool occBack2 = bomPointToVoxel(bomWords, s.posAndRadius.xyz - geoN * (1.35 * h), nearCenter, nearHalf, n, wpc, tmpV);
        if (!occAt && !occBack && !occBack2) {
            floating = true;
        } else {
            needsUpdate = true;
        }
    }

    if (sSceneGen != sceneGenLow8 || outOfVolume || expired || floating) {
        s.posAndRadius.w = 0.0;
        s.geomAndState.y = 0u;
        surfelPool[id] = s;
        uint pushSlot;
        InterlockedAdd(surfelMeta[kMetaFreeTop], 1u, pushSlot);
        if (pushSlot < maxSurfels) {
            surfelMeta[kMetaFreeStackBase + pushSlot] = id;
        }
        uint dummy;
        InterlockedAdd(surfelMeta[kMetaRecycleCount], 1u, dummy);
        return;
    }

    uint dummyAct;
    InterlockedAdd(surfelMeta[kMetaActiveCount], 1u, dummyAct);

    int2 tMin, tMax;
    float2 centerPx, halfPx;
    float zView;
    bool visible = computeSurfelTileBoundsDetailed(sp, s.posAndRadius.xyz, s.posAndRadius.w, tMin, tMax,
                                                   centerPx, halfPx, zView);
    bool hasValidIrr = (state & kSurfelFlagHasValidIrr) != 0u;

    if (visible) {
        state |= kSurfelFlagVisible;
        s.geomAndState.z = frameIdx;
        uint dummyVis;
        InterlockedAdd(surfelMeta[kMetaVisibleCount], 1u, dummyVis);

        float3 sN = unpackOctNormal16(s.geomAndState.x);
        bool passesCull = surfelPassesBackfaceAndSizeCull(sp, s.posAndRadius.xyz, s.posAndRadius.w, sN, zView);
        bool anyDepthTile = false;
        if (passesCull) {
            float halfDepth = computeSurfelDiskHalfDepth(sp, sN, s.posAndRadius.w);
            uint tilesX = sp.screenAndTiles.z;
            uint totalTiles = tilesX * sp.screenAndTiles.w;
            uint depthBase = surfelTileDepthBase(totalTiles);
            for (int ty = tMin.y; ty <= tMax.y; ++ty) {
                uint rowBase = uint(ty) * tilesX;
                for (int tx = tMin.x; tx <= tMax.x; ++tx) {
                    if (!surfelDiskOverlapsTile(centerPx, halfPx, tx, ty)) continue;
                    uint tileIdx = rowBase + uint(tx);
                    uint db = depthBase + tileIdx * 4u;
                    if (!surfelOverlapsTileDepth(surfelTileScratch[db + 0u], surfelTileScratch[db + 1u],
                                                 surfelTileScratch[db + 2u], surfelTileScratch[db + 3u],
                                                 zView, halfDepth)) {
                        continue;
                    }
                    anyDepthTile = true;
                    if (hasValidIrr) {
                        uint prevCnt;
                        InterlockedAdd(surfelTileScratch[tileIdx], 1u, prevCnt);
                    }
                }
            }
        }

        // 3-partition updateQueue: [0..spawnBudget) reserved for surfel_spawn, [spawnBudget..priorityBudget) for
        // urgent maintain (!hasValidIrr/needsUpdate), [priorityBudget..maxUpdates) for warm/sticky/rotation & overflow.
        uint maxUpdates = min(sp.poolAndBudget.z, kSurfelMaxUpdates);
        uint priorityBudget = min(sp.poolAndBudget.w, maxUpdates);
        uint spawnBudget = priorityBudget / 2u;
        uint maintPrioBudget = priorityBudget - spawnBudget;
        uint rotateBudget = maxUpdates - priorityBudget;
        uint stickyCd = (state >> 5u) & 7u;
        uint samples = (state >> 8u) & 0xFFu;
        uint ageSinceLit = (frameIdx >= s.geomAndState.w) ? (frameIdx - s.geomAndState.w) : 0u;

        bool isUrgent = (!hasValidIrr) || needsUpdate;
        bool isWarmup = samples < 4u;
        bool isWarmOrSticky = (samples < 6u) || ((stickyCd > 0u) && (ageSinceLit >= 2u));
        bool dynamicLight = (flags & 8u) != 0u;
        uint rotateMask = dynamicLight ? 3u : 7u;
        uint rotateAge = dynamicLight ? 3u : 8u;
        if (anyDepthTile || !hasValidIrr) {
            bool queued = false;
            if ((isUrgent || isWarmup) && maintPrioBudget > 0u) {
                uint qSlot;
                InterlockedAdd(surfelMeta[kMetaUpdatePriorityCount], 1u, qSlot);
                if (qSlot < maintPrioBudget) {
                    surfelMeta[kMetaUpdateQueueBase + spawnBudget + qSlot] = id;
                    queued = true;
                }
            }
            if (!queued && rotateBudget > 0u &&
                (isUrgent || isWarmOrSticky || ((id + frameIdx) & rotateMask) == 0u || ageSinceLit >= rotateAge)) {
                uint rSlot;
                InterlockedAdd(surfelMeta[kMetaUpdateRotateCount], 1u, rSlot);
                if (rSlot < rotateBudget) {
                    surfelMeta[kMetaUpdateQueueBase + priorityBudget + rSlot] = id;
                }
            }
        }
    } else {
        state &= ~kSurfelFlagVisible;
    }

    if (needsUpdate) state |= kSurfelFlagDirty;
    s.geomAndState.y = state;
    surfelPool[id] = s;
}

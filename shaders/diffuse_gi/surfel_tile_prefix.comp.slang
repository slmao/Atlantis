// Spec 0290 / ADR 0326: Exact 2-level exclusive prefix sum over 16x16 screen tiles + resolve header stamp.
#include "surfel_common.slang"

[[vk::push_constant]] ConstantBuffer<SurfelPrefixPush> push;

[[vk::binding(0, 0)]] StructuredBuffer<SurfelParams> surfelParamsBuf;
[[vk::binding(1, 0)]] RWStructuredBuffer<uint> surfelMeta;
[[vk::binding(2, 0)]] RWStructuredBuffer<uint> surfelTileScratch;
[[vk::binding(3, 0)]] RWStructuredBuffer<uint> surfelTileIndex;

groupshared uint gScan[256];

[shader("compute")]
[numthreads(256, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 localId : SV_GroupThreadID) {
    SurfelParams sp = surfelParamsBuf[0];
    uint tilesX = sp.screenAndTiles.z;
    uint tilesY = sp.screenAndTiles.w;
    uint totalTiles = tilesX * tilesY;
    uint maxSurfels = min(sp.poolAndBudget.x, kSurfelMaxCount);
    uint maxEntries = min(sp.poolAndBudget.y, kSurfelMaxTileEntries);
    uint tid = localId.x;

    if (push.stage == 0u) {
        uint gid = groupId.x * 256u + tid;
        uint raw = (gid < totalTiles) ? surfelTileScratch[gid] : 0u;
        uint clamped = min(raw, kSurfelMaxPerTile);
        if (gid < totalTiles && raw > kSurfelMaxPerTile) {
            uint dummy;
            InterlockedAdd(surfelMeta[kMetaTileOverflowCount], 1u, dummy);
        }
        gScan[tid] = clamped;
        GroupMemoryBarrierWithGroupSync();
        for (uint stride = 1u; stride < 256u; stride <<= 1u) {
            uint addVal = (tid >= stride) ? gScan[tid - stride] : 0u;
            GroupMemoryBarrierWithGroupSync();
            gScan[tid] += addVal;
            GroupMemoryBarrierWithGroupSync();
        }
        uint excl = (tid > 0u) ? gScan[tid - 1u] : 0u;
        if (gid < totalTiles) {
            surfelTileScratch[totalTiles + gid] = excl;
        }
        if (tid == 255u) {
            surfelTileScratch[2u * totalTiles + groupId.x] = gScan[255u];
        }
        return;
    }

    if (push.stage == 1u) {
        uint numBlocks = (totalTiles + 255u) / 256u;
        uint val = (tid < numBlocks) ? surfelTileScratch[2u * totalTiles + tid] : 0u;
        gScan[tid] = val;
        GroupMemoryBarrierWithGroupSync();
        for (uint stride = 1u; stride < 256u; stride <<= 1u) {
            uint addVal = (tid >= stride) ? gScan[tid - stride] : 0u;
            GroupMemoryBarrierWithGroupSync();
            gScan[tid] += addVal;
            GroupMemoryBarrierWithGroupSync();
        }
        uint excl = (tid > 0u) ? gScan[tid - 1u] : 0u;
        if (tid < numBlocks) {
            surfelTileScratch[2u * totalTiles + tid] = excl;
        }
        if (tid == 0u) {
            uint totalEntries = gScan[255u];
            surfelMeta[kMetaTotalTileEntries] = totalEntries;
            if (totalEntries > maxEntries) {
                uint dummy;
                InterlockedAdd(surfelMeta[kMetaTileOverflowCount], 1u, dummy);
            }
            // Snapshot free stack top & record processed BOM revision strictly after maintain finishes.
            surfelMeta[kMetaFreeSnapshot] = min(surfelMeta[kMetaFreeTop], maxSurfels);
            surfelMeta[kMetaLastNearRev] = sp.frameAndFlags.z;
            surfelMeta[kMetaLastSceneGen] = (sp.frameAndFlags.w >> 8u) & 0xFFu;

            // Stamp resolve header [0..15] into DeviceLocal surfelTileIndex.
            surfelTileIndex[0] = sp.screenAndTiles.x;
            surfelTileIndex[1] = sp.screenAndTiles.y;
            surfelTileIndex[2] = tilesX;
            surfelTileIndex[3] = tilesY;
            surfelTileIndex[4] = kSurfelIndexHeaderUints + 2u * totalTiles;
            surfelTileIndex[5] = maxEntries;
            surfelTileIndex[6] = asuint(sp.projectionOffsetScale.z);
            surfelTileIndex[7] = asuint(sp.lifecycleAndCoverage.z);
            for (uint h = 8u; h < kSurfelIndexHeaderUints; ++h) {
                surfelTileIndex[h] = 0u;
            }
        }

        // Spec 0391 / ADR 0416: deterministic cyclic-cursor selection over the 1024-uint candidate bitmap.
        GroupMemoryBarrierWithGroupSync();
        uint maxUpdates = min(sp.poolAndBudget.z, kSurfelMaxUpdates);
        uint priorityBudget = min(sp.poolAndBudget.w, maxUpdates);
        uint rotateBudget = maxUpdates - priorityBudget;
        if (rotateBudget == 0u || maxSurfels == 0u) {
            if (tid == 0u) {
                surfelMeta[kMetaUpdateRotateCount] = 0u;
            }
            return;
        }

        uint cursor = surfelMeta[kMetaRotateCursor] % maxSurfels;
        uint words[4];
        uint totalLocal = 0u;
        uint belowLocal = 0u;
        [unroll]
        for (uint j = 0u; j < 4u; ++j) {
            uint wordIdx = tid * 4u + j;
            uint baseId = wordIdx * 32u;
            uint w = 0u;
            if (baseId < maxSurfels) {
                w = surfelMeta[kMetaRotateBitmapBase + wordIdx];
                uint rem = maxSurfels - baseId;
                if (rem < 32u) {
                    w &= ((1u << rem) - 1u);
                }
            }
            words[j] = w;
            totalLocal += countbits(w);
            if (baseId + 32u <= cursor) {
                belowLocal += countbits(w);
            } else if (baseId < cursor) {
                uint lowBits = cursor - baseId;
                belowLocal += countbits(w & ((1u << lowBits) - 1u));
            }
        }
        // Device + groupshared fence ensures all 1024 bitmap words are read before any write to updateQueue[priorityBudget..].
        AllMemoryBarrierWithGroupSync();

        gScan[tid] = totalLocal;
        GroupMemoryBarrierWithGroupSync();
        for (uint stride = 1u; stride < 256u; stride <<= 1u) {
            uint addVal = (tid >= stride) ? gScan[tid - stride] : 0u;
            GroupMemoryBarrierWithGroupSync();
            gScan[tid] += addVal;
            GroupMemoryBarrierWithGroupSync();
        }
        uint baseRank = (tid > 0u) ? gScan[tid - 1u] : 0u;
        uint totalEligible = gScan[255u];
        GroupMemoryBarrierWithGroupSync();

        gScan[tid] = belowLocal;
        GroupMemoryBarrierWithGroupSync();
        for (uint stride = 1u; stride < 256u; stride <<= 1u) {
            uint addVal = (tid >= stride) ? gScan[tid - stride] : 0u;
            GroupMemoryBarrierWithGroupSync();
            gScan[tid] += addVal;
            GroupMemoryBarrierWithGroupSync();
        }
        uint countBelow = gScan[255u];

        uint emitCount = min(rotateBudget, totalEligible);
        if (tid == 0u) {
            surfelMeta[kMetaUpdateRotateCount] = emitCount;
        }
        if (emitCount > 0u) {
            uint r = baseRank;
            [unroll]
            for (uint j = 0u; j < 4u; ++j) {
                uint w = words[j];
                uint baseId = (tid * 4u + j) * 32u;
                while (w != 0u) {
                    uint bit = firstbitlow(w);
                    w &= (w - 1u);
                    uint id = baseId + bit;
                    uint k = (r >= countBelow) ? (r - countBelow) : (r + totalEligible - countBelow);
                    if (k < emitCount) {
                        surfelMeta[kMetaUpdateQueueBase + priorityBudget + k] = id;
                        if (k == emitCount - 1u) {
                            surfelMeta[kMetaRotateCursor] = (id + 1u) % maxSurfels;
                        }
                    }
                    ++r;
                }
            }
        }
        return;
    }

    // Stage 2: write final (offset, avail|overflowBit) tile table and zero write cursors.
    uint gid = groupId.x * 256u + tid;
    if (gid >= totalTiles) return;
    uint raw = surfelTileScratch[gid];
    uint clamped = min(raw, kSurfelMaxPerTile);
    uint offset = surfelTileScratch[2u * totalTiles + groupId.x] + surfelTileScratch[totalTiles + gid];
    uint avail = (offset < maxEntries) ? min(clamped, maxEntries - offset) : 0u;
    bool ovf = (raw > kSurfelMaxPerTile) || (avail < clamped);
    surfelTileIndex[kSurfelIndexHeaderUints + gid * 2u] = offset;
    surfelTileIndex[kSurfelIndexHeaderUints + gid * 2u + 1u] = avail | (ovf ? 0x80000000u : 0u);
    surfelTileScratch[totalTiles + gid] = 0u;
}

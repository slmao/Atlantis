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

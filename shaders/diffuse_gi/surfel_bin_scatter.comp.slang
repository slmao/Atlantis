// Spec 0290 / ADR 0326: Scatter visible active surfels into all conservatively overlapped 16x16 tiles.
#include "surfel_common.slang"

[[vk::binding(0, 0)]] StructuredBuffer<SurfelParams> surfelParamsBuf;
[[vk::binding(1, 0)]] StructuredBuffer<SurfelGpu> surfelPool;
[[vk::binding(2, 0)]] RWStructuredBuffer<uint> surfelTileScratch;
[[vk::binding(3, 0)]] RWStructuredBuffer<uint> surfelTileIndex;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    SurfelParams sp = surfelParamsBuf[0];
    uint id = tid.x;
    uint maxSurfels = min(sp.poolAndBudget.x, kSurfelMaxCount);
    if (id >= maxSurfels) return;

    SurfelGpu s = surfelPool[id];
    uint reqMask = kSurfelFlagActive | kSurfelFlagVisible | kSurfelFlagHasValidIrr;
    if (s.posAndRadius.w <= 0.0 || (s.geomAndState.y & reqMask) != reqMask) return;

    int2 tMin, tMax;
    float2 centerPx, halfPx;
    float zView;
    if (!computeSurfelTileBoundsDetailed(sp, s.posAndRadius.xyz, s.posAndRadius.w, tMin, tMax,
                                         centerPx, halfPx, zView)) {
        return;
    }
    float3 sN = unpackOctNormal16(s.geomAndState.x);
    if (!surfelPassesBackfaceAndSizeCull(sp, s.posAndRadius.xyz, s.posAndRadius.w, sN, zView)) return;

    float halfDepth = computeSurfelDiskHalfDepth(sp, sN, s.posAndRadius.w);
    uint tilesX = sp.screenAndTiles.z;
    uint totalTiles = tilesX * sp.screenAndTiles.w;
    uint depthBase = surfelTileDepthBase(totalTiles);
    uint listBase = kSurfelIndexHeaderUints + 2u * totalTiles;
    uint maxEntries = min(sp.poolAndBudget.y, kSurfelMaxTileEntries);
    uint packedEntry = packSurfelTileEntry(id, zView, halfDepth);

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
            uint offset = surfelTileIndex[kSurfelIndexHeaderUints + tileIdx * 2u];
            uint avail = surfelTileIndex[kSurfelIndexHeaderUints + tileIdx * 2u + 1u] & 0x7FFFFFFFu;
            if (avail == 0u || offset >= maxEntries) continue;
            uint localSlot;
            InterlockedAdd(surfelTileScratch[totalTiles + tileIdx], 1u, localSlot);
            if (localSlot < avail && (offset + localSlot) < maxEntries) {
                surfelTileIndex[listBase + offset + localSlot] = packedEntry;
            }
        }
    }
}

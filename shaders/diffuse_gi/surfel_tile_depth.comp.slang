// Spec 0301 / ADR 0336: Per-tile linear depth [zMin, zMax] and 32-bit depth-slice occupancy mask.
#include "surfel_common.slang"

[[vk::binding(0, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(1, 0)]] StructuredBuffer<SurfelParams> surfelParamsBuf;
[[vk::binding(2, 0)]] RWStructuredBuffer<uint> surfelTileScratch;
[[vk::binding(3, 0)]] RWStructuredBuffer<uint> surfelMeta;

groupshared float gMinZ[64];
groupshared float gMaxZ[64];
groupshared uint gMask[64];

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 localId : SV_GroupThreadID) {
    SurfelParams sp = surfelParamsBuf[0];
    uint tileX = groupId.x;
    uint tileY = groupId.y;
    uint tilesX = sp.screenAndTiles.z;
    uint tilesY = sp.screenAndTiles.w;
    if (tileX >= tilesX || tileY >= tilesY) return;

    uint tid = localId.y * 8u + localId.x;
    // Fused per-frame transient counter reset [4..12]; preserve persistent kMetaRotateCursor (13) except on reset/scene change.
    if (tileX == 0u && tileY == 0u) {
        if (tid < 9u) {
            surfelMeta[4u + tid] = 0u;
        } else if (tid == 9u) {
            uint flags = sp.frameAndFlags.w;
            uint sceneGenLow8 = (flags >> 8u) & 0xFFu;
            if ((flags & 1u) != 0u || surfelMeta[kMetaLastSceneGen] != sceneGenLow8) {
                surfelMeta[kMetaRotateCursor] = 0u;
            }
        }
    }
    // Spec 0391 / ADR 0416: clear 1024-uint rotation candidate bitmap [7168..8192) only when rotateBudget > 0 (disjoint from priority).
    uint maxUpdates = min(sp.poolAndBudget.z, kSurfelMaxUpdates);
    uint priorityBudget = min(sp.poolAndBudget.w, maxUpdates);
    if (maxUpdates > priorityBudget) {
        uint totalTiles = max(tilesX * tilesY, 1u);
        uint totalThreads = totalTiles * 64u;
        uint linearTid = (tileY * tilesX + tileX) * 64u + tid;
        for (uint bi = linearTid; bi < kMetaRotateBitmapUints; bi += totalThreads) {
            surfelMeta[kMetaRotateBitmapBase + bi] = 0u;
        }
    }
    int2 extent = int2(sp.screenAndTiles.xy);
    int2 basePx = int2(tileX * 16u + localId.x * 2u, tileY * 16u + localId.y * 2u);

    float zs[4] = {0.0, 0.0, 0.0, 0.0};
    float myMin = 1e30;
    float myMax = 0.0;

    [unroll]
    for (int dy = 0; dy < 2; ++dy) {
        [unroll]
        for (int dx = 0; dx < 2; ++dx) {
            int2 px = basePx + int2(dx, dy);
            if (px.x < extent.x && px.y < extent.y) {
                float hw = sceneDepth.Load(int3(px, 0));
                if (hw < 1.0) {
                    float z = sp.projection.w / (hw + sp.projection.z);
                    if (isfinite(z) && z > 0.0 && z <= 65000.0) {
                        zs[dy * 2 + dx] = z;
                        myMin = min(myMin, z);
                        myMax = max(myMax, z);
                    }
                }
            }
        }
    }

    gMinZ[tid] = myMin;
    gMaxZ[tid] = myMax;
    GroupMemoryBarrierWithGroupSync();

    for (uint stride = 32u; stride > 0u; stride >>= 1u) {
        if (tid < stride) {
            gMinZ[tid] = min(gMinZ[tid], gMinZ[tid + stride]);
            gMaxZ[tid] = max(gMaxZ[tid], gMaxZ[tid + stride]);
        }
        GroupMemoryBarrierWithGroupSync();
    }

    float tileMinZ = gMinZ[0];
    float tileMaxZ = gMaxZ[0];
    bool valid = (tileMinZ <= tileMaxZ) && (tileMaxZ > 0.0);

    uint localMask = 0u;
    if (valid) {
        float span = tileMaxZ - tileMinZ;
        float invSpan = (span >= 1e-3) ? (32.0 / span) : 0.0;
        [unroll]
        for (int i = 0; i < 4; ++i) {
            float z = zs[i];
            if (z > 0.0) {
                uint b = (span >= 1e-3) ? uint(clamp(floor((z - tileMinZ) * invSpan), 0.0, 31.0)) : 0u;
                localMask |= (1u << b);
            }
        }
    }
    gMask[tid] = localMask;
    GroupMemoryBarrierWithGroupSync();

    for (uint stride = 32u; stride > 0u; stride >>= 1u) {
        if (tid < stride) {
            gMask[tid] |= gMask[tid + stride];
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (tid == 0u) {
        uint tileIdx = tileY * tilesX + tileX;
        uint totalTiles = tilesX * tilesY;
        surfelTileScratch[tileIdx] = 0u;
        uint base = surfelTileDepthBase(totalTiles) + tileIdx * 4u;
        surfelTileScratch[base + 0u] = valid ? asuint(tileMinZ) : 0u;
        surfelTileScratch[base + 1u] = valid ? asuint(tileMaxZ) : 0u;
        surfelTileScratch[base + 2u] = valid ? gMask[0] : 0u;
        surfelTileScratch[base + 3u] = valid ? 1u : 0u;
    }
}

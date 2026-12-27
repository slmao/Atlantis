// Spec 0301 / ADR 0336: Uncontaminated coplanar bilateral Surfel spatial filter.
// Reads raw temporal EMA from surfelRawIrr and writes display-ready irradiance to surfelPool.irradianceAndStats.xy.
#include "surfel_common.slang"

[[vk::binding(0, 0)]] StructuredBuffer<SurfelParams> surfelParamsBuf;
[[vk::binding(1, 0)]] StructuredBuffer<uint> surfelTileIndex;
[[vk::binding(2, 0)]] StructuredBuffer<uint> surfelMeta;
[[vk::binding(3, 0)]] StructuredBuffer<uint2> surfelRawIrr;
[[vk::binding(4, 0)]] RWStructuredBuffer<SurfelGpu> surfelPool;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    SurfelParams sp = surfelParamsBuf[0];
    uint maxUpdates = min(sp.poolAndBudget.z, kSurfelMaxUpdates);
    uint slot = tid.x;
    if (slot >= maxUpdates) return;

    uint priorityBudget = min(sp.poolAndBudget.w, maxUpdates);
    uint spawnBudget = priorityBudget / 2u;
    uint maintPrioBudget = priorityBudget - spawnBudget;
    uint rotateBudget = maxUpdates - priorityBudget;
    bool activeSlot = false;
    if (slot < spawnBudget) {
        uint snap = surfelMeta[kMetaFreeSnapshot];
        uint spawned = min(surfelMeta[kMetaAllocCursor], min(snap, spawnBudget));
        activeSlot = slot < spawned;
    } else if (slot < priorityBudget) {
        uint pIdx = slot - spawnBudget;
        uint pCount = min(surfelMeta[kMetaUpdatePriorityCount], maintPrioBudget);
        activeSlot = pIdx < pCount;
    } else {
        uint rIdx = slot - priorityBudget;
        uint rCount = min(surfelMeta[kMetaUpdateRotateCount], rotateBudget);
        activeSlot = rIdx < rCount;
    }
    if (!activeSlot) return;

    uint id = surfelMeta[kMetaUpdateQueueBase + slot];
    uint maxSurfels = min(sp.poolAndBudget.x, kSurfelMaxCount);
    if (id >= maxSurfels) return;

    float4 posRad = surfelPool[id].posAndRadius;
    uint4 gs = surfelPool[id].geomAndState;
    uint reqMask = kSurfelFlagActive | kSurfelFlagVisible | kSurfelFlagHasValidIrr;
    if (posRad.w <= 0.0 || (gs.y & reqMask) != reqMask) return;

    uint2 selfRaw = surfelRawIrr[id];
    if (sp.projectionOffsetScale.w >= 0.0) {
        surfelPool[id].irradianceAndStats.x = selfRaw.x;
        surfelPool[id].irradianceAndStats.y = selfRaw.y;
        return;
    }

    float4 selfIrrRel = unpackHalf4(selfRaw);
    float3 selfIrr = max(selfIrrRel.rgb, float3(0.0));
    float selfRel = saturate(selfIrrRel.a);

    float3 vPos = mul(sp.viewMatrix, float4(posRad.xyz, 1.0)).xyz;
    float zView = -vPos.z;
    float4 clip = mul(sp.viewProj, float4(posRad.xyz, 1.0));
    if (zView <= 0.05 || !all(isfinite(clip)) || clip.w <= 0.05) {
        surfelPool[id].irradianceAndStats.x = selfRaw.x;
        surfelPool[id].irradianceAndStats.y = selfRaw.y;
        return;
    }
    float2 uv = (clip.xy / clip.w) * 0.5 + 0.5;
    if (uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0) {
        surfelPool[id].irradianceAndStats.x = selfRaw.x;
        surfelPool[id].irradianceAndStats.y = selfRaw.y;
        return;
    }

    uint tilesX = surfelTileIndex[2];
    uint tilesY = surfelTileIndex[3];
    uint listBase = surfelTileIndex[4];
    uint maxEntries = surfelTileIndex[5];
    if (tilesX == 0u || tilesY == 0u) {
        surfelPool[id].irradianceAndStats.x = selfRaw.x;
        surfelPool[id].irradianceAndStats.y = selfRaw.y;
        return;
    }

    int tx = int(min(uint(uv.x * float(sp.screenAndTiles.x)) >> 4u, tilesX - 1u));
    int ty = int(min(uint(uv.y * float(sp.screenAndTiles.y)) >> 4u, tilesY - 1u));
    int maxTx = int(tilesX) - 1;
    int maxTy = int(tilesY) - 1;
    float2 extentF = float2(sp.screenAndTiles.xy);

    float3 selfN = unpackOctNormal16(gs.x);
    float selfR = posRad.w;
    uint selfBodySlot = (gs.y >> 24u) & 0xFFu;
    bool nearDynamic = (gs.y & kSurfelFlagNearDynamic) != 0u;
    uint selfLitVer = asuint(surfelPool[id].originAndPad.w);
    bool forceWide = (selfBodySlot > 0u) || nearDynamic;
    bool useWide = forceWide || (zView < 6.0);
    int tileRad = useWide ? 2 : 1;
    float filterScale = forceWide ? 4.4 : (useWide ? 3.8 : 3.2);
    float filterCap = forceWide ? 1.05 : (useWide ? 0.95 : 0.85);
    float filterDepthHalf = computeSurfelDiskHalfDepth(sp, selfN, min(filterScale * selfR, filterCap));
    uint selfZMinQ = encodeSurfelLogDepth8(zView - filterDepthHalf, false);
    uint selfZMaxQ = encodeSurfelLogDepth8(zView + filterDepthHalf, true);

    float3 nbSumIrr = float3(0.0);
    float nbSumW = 0.0;
    uint nbCount = 0u;

    // 5x5 cross-tile search for close foreground surfaces (< 6m) and dynamic/near-dynamic surfels;
    // mid/far surfaces (>= 6m, e.g. Bistro streets/facades) keep 3x3 with zero discontinuity across neighbors.
    [loop]
    for (int oy = -tileRad; oy <= tileRad; ++oy) {
        int nty = ty + oy;
        if (nty < 0 || nty > maxTy) continue;
        uint rowBase = uint(nty) * tilesX;
        [loop]
        for (int ox = -tileRad; ox <= tileRad; ++ox) {
            int ntx = tx + ox;
            if (ntx < 0 || ntx > maxTx) continue;
            uint tileIdx = rowBase + uint(ntx);
            uint offset = surfelTileIndex[kSurfelIndexHeaderUints + tileIdx * 2u];
            uint count = min(surfelTileIndex[kSurfelIndexHeaderUints + tileIdx * 2u + 1u] & 0x7FFFFFFFu, kSurfelMaxPerTile);
            if (count == 0u || offset >= maxEntries) continue;
            uint perTileCap = (ox == 0 && oy == 0) ? 20u : ((abs(ox) <= 1 && abs(oy) <= 1) ? 10u : 6u);
            count = min(min(count, maxEntries - offset), perTileCap);

            [loop]
            for (uint k = 0u; k < count; ++k) {
                if (nbCount >= 28u) break;
                uint entry = surfelTileIndex[listBase + offset + k];
                uint zMinQ = (entry >> 16u) & 0xFFu;
                uint zMaxQ = (entry >> 24u) & 0xFFu;
                if (selfZMaxQ < zMinQ || selfZMinQ > zMaxQ) continue;
                uint nid = entry & 0xFFFFu;
                if (nid == id || nid >= maxSurfels) continue;

                float4 nPosRad = surfelPool[nid].posAndRadius;
                float nR = nPosRad.w;
                if (nR <= 0.0) continue;

                float3 d = nPosRad.xyz - posRad.xyz;
                float d2 = dot(d, d);
                float maxR = max(selfR, nR);
                float filterR = min(filterScale * maxR, filterCap);
                if (d2 >= filterR * filterR) continue;

                uint4 nGs = surfelPool[nid].geomAndState;
                if ((nGs.y & (kSurfelFlagActive | kSurfelFlagHasValidIrr)) != (kSurfelFlagActive | kSurfelFlagHasValidIrr)) {
                    continue;
                }
                if (((nGs.y >> 24u) & 0xFFu) != selfBodySlot) continue;
                if (asuint(surfelPool[nid].originAndPad.w) != selfLitVer) continue;

                float3 nN = unpackOctNormal16(nGs.x);
                float nDot = dot(selfN, nN);
                if (nDot <= 0.86) continue;

                float planeErr = max(abs(dot(d, selfN)), abs(dot(d, nN)));
                float planeTol = max(0.16 * maxR, 0.02);
                if (planeErr >= planeTol) continue;

                // Deduplicate surfels binned across adjacent tiles in the search window via projected home tile.
                float4 nClip = mul(sp.viewProj, float4(nPosRad.xyz, 1.0));
                if (nClip.w > 0.05) {
                    float2 nUv = (nClip.xy / nClip.w) * 0.5 + 0.5;
                    int htx = clamp(int(floor(nUv.x * extentF.x * (1.0 / 16.0))), 0, maxTx);
                    int hty = clamp(int(floor(nUv.y * extentF.y * (1.0 / 16.0))), 0, maxTy);
                    if (abs(htx - tx) <= tileRad && abs(hty - ty) <= tileRad && (htx != ntx || hty != nty)) continue;
                }

                float4 nIrrRel = unpackHalf4(surfelRawIrr[nid]);
                float nRel = saturate(nIrrRel.a);
                if (nRel <= 1e-4) continue;

                float h = dot(d, selfN);
                float tang2 = max(d2 - h * h, 0.0);
                float spW = exp(-0.65 * tang2 / max(filterR * filterR, 1e-6));
                float nW = smoothstep(0.86, 0.97, nDot);
                float pW = smoothstep(planeTol, 0.25 * planeTol, planeErr);
                float nSamp = float((nGs.y >> 8u) & kSurfelSampleMask);
                float confW = nRel * (0.35 + 0.65 * saturate(nSamp * 0.08));
                float w = spW * nW * pW * confW;
                if (w <= 1e-5) continue;

                nbSumIrr += max(nIrrRel.rgb, float3(0.0)) * w;
                nbSumW += w;
                ++nbCount;
            }
            if (nbCount >= 28u) break;
        }
        if (nbCount >= 28u) break;
    }

    float3 outIrr = selfIrr;
    if (nbSumW > 1e-5 && nbCount > 0u) {
        float3 nbMean = nbSumIrr / nbSumW;
        float selfLum = dot(selfIrr, float3(0.2126, 0.7152, 0.0722));
        float nbLum = dot(nbMean, float3(0.2126, 0.7152, 0.0722));
        float selfSamp = float((gs.y >> 8u) & kSurfelSampleMask);
        float selfW = max(selfRel, 0.15) * (0.18 + 0.55 * saturate(selfSamp * 0.08));
        float3 clampedSelf = selfIrr;
        // Damp isolated bright fireflies or dark Monte Carlo misses on coplanar flat surfaces.
        if (nbCount >= 2u) {
            if (selfLum > nbLum * 1.48 + 0.05 && selfLum > 1e-5) {
                float targetLum = nbLum * 1.28 + 0.04;
                clampedSelf = selfIrr * (targetLum / selfLum);
            } else if (nbLum > 0.003 && selfLum < nbLum * 0.72) {
                clampedSelf = lerp(selfIrr, nbMean, 0.85);
            }
        }
        outIrr = (clampedSelf * selfW + nbSumIrr) / (selfW + nbSumW);
        if (!all(isfinite(outIrr))) outIrr = selfIrr;
    }

    uint2 outPacked = packHalf4(float4(max(outIrr, float3(0.0)), selfRel));
    // Disjoint member write: bytes [32..39] are never read by other threads during this dispatch.
    surfelPool[id].irradianceAndStats.x = outPacked.x;
    surfelPool[id].irradianceAndStats.y = outPacked.y;
}

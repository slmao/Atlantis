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

    uint tx = min(uint(uv.x * float(sp.screenAndTiles.x)) >> 4u, tilesX - 1u);
    uint ty = min(uint(uv.y * float(sp.screenAndTiles.y)) >> 4u, tilesY - 1u);
    uint tileIdx = ty * tilesX + tx;
    uint offset = surfelTileIndex[kSurfelIndexHeaderUints + tileIdx * 2u];
    uint count = min(surfelTileIndex[kSurfelIndexHeaderUints + tileIdx * 2u + 1u] & 0x7FFFFFFFu, kSurfelMaxPerTile);
    if (count == 0u || offset >= maxEntries) {
        surfelPool[id].irradianceAndStats.x = selfRaw.x;
        surfelPool[id].irradianceAndStats.y = selfRaw.y;
        return;
    }
    count = min(min(count, maxEntries - offset), 24u);

    float3 selfN = unpackOctNormal16(gs.x);
    float selfR = posRad.w;
    uint selfLitVer = asuint(surfelPool[id].originAndPad.w);
    uint selfLogZ = encodeSurfelLogDepth8(zView, false);

    float3 nbSumIrr = float3(0.0);
    float nbSumW = 0.0;
    uint nbCount = 0u;

    [loop]
    for (uint k = 0u; k < count; ++k) {
        uint entry = surfelTileIndex[listBase + offset + k];
        uint zMinQ = (entry >> 16u) & 0xFFu;
        uint zMaxQ = (entry >> 24u) & 0xFFu;
        if (selfLogZ < zMinQ || selfLogZ > zMaxQ) continue;
        uint nid = entry & 0xFFFFu;
        if (nid == id || nid >= maxSurfels) continue;

        float4 nPosRad = surfelPool[nid].posAndRadius;
        float nR = nPosRad.w;
        if (nR <= 0.0) continue;
        uint4 nGs = surfelPool[nid].geomAndState;
        if ((nGs.y & (kSurfelFlagActive | kSurfelFlagHasValidIrr)) != (kSurfelFlagActive | kSurfelFlagHasValidIrr)) {
            continue;
        }
        if (asuint(surfelPool[nid].originAndPad.w) != selfLitVer) continue;

        float3 d = nPosRad.xyz - posRad.xyz;
        float d2 = dot(d, d);
        float maxR = max(selfR, nR);
        float filterR = 2.2 * maxR;
        if (d2 >= filterR * filterR) continue;

        float3 nN = unpackOctNormal16(nGs.x);
        float nDot = dot(selfN, nN);
        if (nDot <= 0.85) continue;

        float planeErr = max(abs(dot(d, selfN)), abs(dot(d, nN)));
        float planeTol = max(0.18 * maxR, 0.025);
        if (planeErr >= planeTol) continue;

        float4 nIrrRel = unpackHalf4(surfelRawIrr[nid]);
        float nRel = saturate(nIrrRel.a);
        if (nRel <= 1e-4) continue;

        float h = dot(d, selfN);
        float tang2 = max(d2 - h * h, 0.0);
        float spW = exp(-2.5 * tang2 / max(filterR * filterR, 1e-6));
        float nW = smoothstep(0.85, 0.97, nDot);
        float pW = smoothstep(planeTol, 0.25 * planeTol, planeErr);
        float nSamp = float((nGs.y >> 8u) & 0xFFu);
        float confW = nRel * (0.45 + 0.55 * saturate(nSamp * 0.125));
        float w = spW * nW * pW * confW;
        if (w <= 1e-5) continue;

        nbSumIrr += max(nIrrRel.rgb, float3(0.0)) * w;
        nbSumW += w;
        ++nbCount;
    }

    float3 outIrr = selfIrr;
    if (nbSumW > 1e-5 && nbCount > 0u) {
        float3 nbMean = nbSumIrr / nbSumW;
        float selfLum = dot(selfIrr, float3(0.2126, 0.7152, 0.0722));
        float nbLum = dot(nbMean, float3(0.2126, 0.7152, 0.0722));
        float selfSamp = float((gs.y >> 8u) & 0xFFu);
        float selfW = max(selfRel, 0.20) * (0.50 + 0.50 * saturate(selfSamp * 0.125));
        float3 clampedSelf = selfIrr;
        // Damp isolated bright fireflies or dark Monte Carlo misses on coplanar flat surfaces.
        if (nbCount >= 2u) {
            if (selfLum > nbLum * 2.4 + 0.12 && selfLum > 1e-5) {
                float targetLum = nbLum * 1.8 + 0.08;
                clampedSelf = selfIrr * (targetLum / selfLum);
            } else if (selfLum < nbLum * 0.40 - 0.002) {
                clampedSelf = lerp(selfIrr, nbMean, 0.55);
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

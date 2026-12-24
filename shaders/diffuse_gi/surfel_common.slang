// Spec 0290 / ADR 0326: Persistent world-space Surfel GI layouts, tile binning, and fragment reconstruction.
#ifndef ATLANTIS_SURFEL_COMMON_SLANG
#define ATLANTIS_SURFEL_COMMON_SLANG

#include "roma_common.slang"

static const uint kSurfelMaxCount = 32768u;
static const uint kSurfelMaxUpdates = 8192u;
static const uint kSurfelMaxTileEntries = 262144u;
static const uint kSurfelMaxPerTile = 48u;
static const uint kSurfelIndexHeaderUints = 16u;

// surfelMeta[] layout: [0..15] header counters, [16..16+32767] freeStack, [32784..32784+8191] updateQueue.
static const uint kMetaFreeTop = 0u;
static const uint kMetaFreeSnapshot = 1u;
static const uint kMetaLastNearRev = 2u;
static const uint kMetaLastSceneGen = 3u;
static const uint kMetaAllocCursor = 4u;
static const uint kMetaActiveCount = 5u;
static const uint kMetaVisibleCount = 6u;
static const uint kMetaRecycleCount = 7u;
static const uint kMetaSpawnCount = 8u;
static const uint kMetaUpdatePriorityCount = 9u;
static const uint kMetaUpdateRotateCount = 10u;
static const uint kMetaTotalTileEntries = 11u;
static const uint kMetaTileOverflowCount = 12u;
static const uint kMetaFreeStackBase = 16u;
static const uint kMetaUpdateQueueBase = 16u + kSurfelMaxCount;

// SurfelGpu::geomAndState.y flag bits.
static const uint kSurfelFlagActive = 1u;
static const uint kSurfelFlagDirty = 2u;
static const uint kSurfelFlagVisible = 4u;
static const uint kSurfelFlagHasValidIrr = 8u;
static const uint kSurfelFlagCosineMode = 16u;

// 64-byte persistent world-space Surfel (4 x uint4 for coalesced fragment/compute access).
struct SurfelGpu {
    float4 posAndRadius;        // xyz = worldPos, w = worldRadius (<= 0 inactive)
    uint4  geomAndState;        // x = octNormal16(geoN), y = flags|sticky[5..7]|samples[8..15]|sceneGen[16..23],
                                // z = lastVisibleFrame, w = lastLitFrame
    uint4  irradianceAndStats;  // xy = half4(irr.rgb, reliability), z = half2(meanLum, meanLumSq),
                                // w = half2(maxRayShare, safeOriginConf)
    float4 originAndPad;        // xyz = cached BOM-checked safe ray origin, w = asfloat(litVersion)
};

// 256-byte per-frame host-visible parameters buffer for Surfel compute passes.
struct SurfelParams {
    float4x4 viewProj;              // world -> clip
    float4x4 viewMatrix;            // world -> view
    float4   projection;            // {1/p[0], 1/p[5], p[10], p[14]}
    float4   camWorldPosAndBias;    // xyz = camWorldPos, w = maxRayBias (1.5h)
    uint4    screenAndTiles;        // {width, height, tilesX, tilesY}
    uint4    poolAndBudget;         // {maxSurfels, maxTileEntries, maxUpdatesPerFrame, priorityBudget}
    uint4    frameAndFlags;         // {frameIndex, lightingVersion, nearUploadRevision, flags}
                                    // flags: bit0=resetPool, bit1=freezeSpawn, bit2=enableCosineSupplement,
                                    //        bits[8..15]=sceneGenLow8
    float4   tuning;                // {targetRadiusPx, minWorldRadius, maxWorldRadius, spawnThreshold}
    float4   projectionOffsetScale; // {p[8], p[9], surfelBlendScale, constantOverride (<0 off)}
    float4   lifecycleAndCoverage;  // {maxOffscreenFrames, pressureOffscreenFrames, coverageGain, pad}
};

struct SurfelPrefixPush {
    uint stage;  // 0 = block scan, 1 = block-sums scan & header, 2 = add offsets & write tile table
};

// Deterministic conservative sphere -> 16x16 screen-tile rect shared by surfel_maintain & surfel_bin_scatter.
bool computeSurfelTileBounds(SurfelParams sp, float3 worldPos, float radius,
                             out int2 outTileMin, out int2 outTileMax) {
    outTileMin = int2(0, 0);
    outTileMax = int2(-1, -1);
    if (radius <= 0.0 || !all(isfinite(worldPos))) return false;

    float3 vPos = mul(sp.viewMatrix, float4(worldPos, 1.0)).xyz;
    float zView = -vPos.z;
    if (zView + radius <= 0.05) return false;

    float4 clip = mul(sp.viewProj, float4(worldPos, 1.0));
    if (!all(isfinite(clip)) || clip.w <= 0.05) return false;
    float2 ndcCenter = clip.xy / clip.w;

    float zClosest = max(zView - radius, 0.05);
    float invProjX = abs(sp.projection.x) > 1e-6 ? abs(1.0 / sp.projection.x) : 1.0;
    float invProjY = abs(sp.projection.y) > 1e-6 ? abs(1.0 / sp.projection.y) : 1.0;
    float2 halfNdc = float2(radius * invProjX / zClosest, radius * invProjY / zClosest);

    float2 uvMin = (ndcCenter - halfNdc) * 0.5 + 0.5;
    float2 uvMax = (ndcCenter + halfNdc) * 0.5 + 0.5;
    if (uvMax.x < 0.0 || uvMax.y < 0.0 || uvMin.x > 1.0 || uvMin.y > 1.0) return false;

    int2 maxTile = int2(int(sp.screenAndTiles.z) - 1, int(sp.screenAndTiles.w) - 1);
    if (maxTile.x < 0 || maxTile.y < 0) return false;

    float2 extentF = float2(sp.screenAndTiles.xy);
    int2 tMin = clamp(int2(floor(uvMin * extentF * (1.0 / 16.0))), int2(0, 0), maxTile);
    int2 tMax = clamp(int2(floor(uvMax * extentF * (1.0 / 16.0))), int2(0, 0), maxTile);

    // Cap projected footprint to <= 8x8 tiles around center to bound near-plane worst-case binning.
    int2 tCenter = clamp(int2(floor((ndcCenter * 0.5 + 0.5) * extentF * (1.0 / 16.0))), int2(0, 0), maxTile);
    tMin = max(tMin, tCenter - int2(4, 4));
    tMax = min(tMax, tCenter + int2(3, 3));
    if (tMin.x > tMax.x || tMin.y > tMax.y) return false;

    outTileMin = tMin;
    outTileMax = tMax;
    return true;
}

// Reconstruct packed ScreenProbe irradiance from raw b12(uint)/b13(uint4) buffers (zero layout change vs Spec 0278).
float4 evaluateScreenProbeIrradiancePacked(StructuredBuffer<uint> indexBuf, StructuredBuffer<uint4> dataBuf,
                                           int2 pixel, float3 worldPos, float3 worldN, float depth,
                                           out float outBlendScale) {
    // ScreenProbeParams offsets: screenAndTiles @ [40..43], temporalAndFilter @ [48..51], projectionOffsetAndPad @ [52..55].
    int2 tiles = int2(int(indexBuf[42]), int(indexBuf[43]));
    outBlendScale = asfloat(indexBuf[54]);
    if (tiles.x <= 0 || tiles.y <= 0) return float4(0.0);

    float2 tileF = (float2(pixel) + 0.5) * (1.0 / 16.0) - 0.5;
    int2 baseTile = int2(floor(tileF));
    float2 frac = saturate(tileF - float2(baseTile));
    float planeTol = max(asfloat(indexBuf[49]), 0.005 * depth);
    float normalCosMin = asfloat(indexBuf[50]);

    float3 sumIrr = float3(0.0);
    float sumW = 0.0;
    float sumSupport = 0.0;
    uint tilesXU = uint(tiles.x);

    for (int dy = 0; dy <= 1; ++dy) {
        int ty = baseTile.y + dy;
        if (ty < 0 || ty >= tiles.y) continue;
        float by = (dy == 0) ? (1.0 - frac.y) : frac.y;
        for (int dx = 0; dx <= 1; ++dx) {
            int tx = baseTile.x + dx;
            if (tx < 0 || tx >= tiles.x) continue;
            float bw = ((dx == 0) ? (1.0 - frac.x) : frac.x) * by;
            if (bw <= 0.0) continue;
            uint baseU4 = (uint(ty) * tilesXU + uint(tx)) * 3u;
            uint4 a1 = dataBuf[baseU4 + 1u];
            if ((a1.y & 0x10000u) == 0u) continue;
            float4 posDepth = asfloat(dataBuf[baseU4]);
            if (posDepth.w <= 0.0) continue;
            float3 aN = unpackOctNormal16(a1.x);
            float nDot = dot(aN, worldN);
            if (nDot <= normalCosMin) continue;
            float planeOff = abs(dot(posDepth.xyz - worldPos, worldN));
            if (planeOff >= planeTol) continue;
            float zRel = abs(posDepth.w - depth) / max(depth, 0.1);
            if (zRel >= 0.12) continue;

            float planeW = saturate(1.0 - planeOff / planeTol);
            float normW = saturate((nDot - normalCosMin) / max(1.0 - normalCosMin, 1e-3));
            float depthW = saturate((0.12 - zRel) * 40.0);
            float4 irrC = unpackHalf4(a1.zw);
            float quality = planeW * normW * depthW * saturate(irrC.a);
            float w = bw * quality;
            sumIrr += irrC.rgb * w;
            sumW += w;
            sumSupport += saturate(bw * 4.0) * quality;
        }
    }

    if (sumW <= 1e-6 || sumSupport <= 1e-6) return float4(0.0);
    return float4(max(sumIrr / sumW, float3(0.0)), saturate(sumSupport));
}

// Per-pixel C1 zero-boundary Surfel reconstruction inside DeferredResolve (b12=surfelTileIndex, b13=surfelPool).
float4 evaluateSurfelIrradiance(StructuredBuffer<uint> tileIndexBuf, StructuredBuffer<uint4> surfelPoolBuf,
                                int2 pixel, float3 worldPos, float3 pixelGeoN, float3 shadingN,
                                out float outBlendScale) {
    uint tilesX = tileIndexBuf[2];
    uint tilesY = tileIndexBuf[3];
    uint listBase = tileIndexBuf[4];
    uint maxEntries = tileIndexBuf[5];
    outBlendScale = asfloat(tileIndexBuf[6]);
    float coverageGain = max(asfloat(tileIndexBuf[7]), 0.5);
    if (tilesX == 0u || tilesY == 0u) return float4(0.0);

    uint tx = min(uint(max(pixel.x, 0)) >> 4u, tilesX - 1u);
    uint ty = min(uint(max(pixel.y, 0)) >> 4u, tilesY - 1u);
    uint tileIdx = ty * tilesX + tx;
    uint offset = tileIndexBuf[kSurfelIndexHeaderUints + tileIdx * 2u];
    uint countRaw = tileIndexBuf[kSurfelIndexHeaderUints + tileIdx * 2u + 1u];
    bool overflowed = (countRaw & 0x80000000u) != 0u;
    uint count = min(countRaw & 0x7FFFFFFFu, kSurfelMaxPerTile);
    if (count == 0u || offset >= maxEntries) return float4(0.0);
    count = min(count, maxEntries - offset);

    float3 sumIrr = float3(0.0);
    float sumW = 0.0;
    float sumSupport = 0.0;

    [loop]
    for (uint k = 0u; k < count; ++k) {
        uint surfelId = tileIndexBuf[listBase + offset + k];
        if (surfelId >= kSurfelMaxCount) continue;
        uint baseU4 = surfelId * 4u;
        float4 posRad = asfloat(surfelPoolBuf[baseU4]);
        float r = posRad.w;
        if (r <= 0.0) continue;

        float3 d = worldPos - posRad.xyz;
        float d2 = dot(d, d);
        float r2 = r * r;
        if (d2 >= r2 * 1.07) continue;

        uint4 gs = surfelPoolBuf[baseU4 + 1u];
        if ((gs.y & (kSurfelFlagActive | kSurfelFlagHasValidIrr)) != (kSurfelFlagActive | kSurfelFlagHasValidIrr)) {
            continue;
        }
        float3 sN = unpackOctNormal16(gs.x);
        float nDot = dot(pixelGeoN, sN);
        if (nDot <= 0.55) continue;

        float hSurf = dot(d, sN);
        float hPix = dot(d, pixelGeoN);
        float planeErr = max(abs(hSurf), abs(hPix));
        float planeTol = max(0.25 * r, 0.03);
        if (planeErr >= planeTol) continue;

        float tang2 = max(d2 - hSurf * hSurf, 0.0);
        float kern = saturate(1.0 - tang2 / max(r2, 1e-6));
        if (kern <= 0.0) continue;

        float planeW = smoothstep(planeTol, 0.25 * planeTol, planeErr);
        float normW = smoothstep(0.55, 0.90, nDot);
        // Gentle shading-normal modulation prevents normal-mapped creases from receiving opposite-facing irradiance.
        float shadeGate = smoothstep(0.0, 0.45, dot(shadingN, sN));
        float geomW = (kern * kern) * planeW * normW * (0.25 + 0.75 * shadeGate);
        if (geomW <= 1e-6) continue;

        uint4 irrStats = surfelPoolBuf[baseU4 + 2u];
        float4 irrRel = unpackHalf4(irrStats.xy);
        float rel = saturate(irrRel.a);
        if (rel <= 1e-4) continue;

        float w = geomW * rel;
        sumIrr += irrRel.rgb * w;
        sumW += w;
        sumSupport += w;
    }

    if (sumW <= 1e-6) return float4(0.0);
    // Linear clamped support reaches exact 1.0 on well-covered interiors so DeferredResolve skips redundant WorldProbe taps.
    float supportConf = saturate(sumSupport * coverageGain);
    if (overflowed) supportConf *= 0.75;
    return float4(max(sumIrr / sumW, float3(0.0)), supportConf);
}

#endif

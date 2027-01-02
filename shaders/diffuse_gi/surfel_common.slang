// Spec 0290 / ADR 0326: Persistent world-space Surfel GI layouts, tile binning, and fragment reconstruction.
#ifndef ATLANTIS_SURFEL_COMMON_SLANG
#define ATLANTIS_SURFEL_COMMON_SLANG

#include "roma_common.slang"

static const uint kSurfelMaxCount = 32768u;
static const uint kSurfelMaxUpdates = 8192u;
static const uint kSurfelMaxTileEntries = 262144u;
static const uint kSurfelMaxPerTile = 48u;
static const uint kSurfelIndexHeaderUints = 16u;

uint surfelTileDepthBase(uint totalTiles) {
    return 2u * totalTiles + 256u;
}

// Quantize linear view depth [0.05, 128] m into 8-bit log2 bin (~3.1%/step).
uint encodeSurfelLogDepth8(float z, bool roundUp) {
    float cl = clamp(z, 0.05, 128.0);
    float u = log2(cl * 20.0) * (255.0 / 11.32192809);
    return uint(clamp(roundUp ? ceil(u) : floor(u), 0.0, 255.0));
}

uint packSurfelTileEntry(uint surfelId, float zView, float halfDepth) {
    uint qMin = encodeSurfelLogDepth8(zView - halfDepth, false);
    uint qMax = encodeSurfelLogDepth8(zView + halfDepth, true);
    return (surfelId & 0xFFFFu) | (qMin << 16u) | (qMax << 24u);
}

// Conservative view-space Z half-extent of an oriented surfel disk cylinder (radius, planeTol).
float computeSurfelDiskHalfDepth(SurfelParams sp, float3 sN, float radius) {
    float3 vN = mul((float3x3)sp.viewMatrix, sN);
    float vz = min(abs(vN.z), 1.0);
    float planeTol = max(0.25 * radius, 0.03);
    return (radius * sqrt(max(1.0 - vz * vz, 0.0)) + planeTol * vz) * 1.05 + 0.01;
}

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
static const uint kMetaRotateCursor = 13u;  // Spec 0391 / ADR 0416: persistent cyclic rotation cursor.
static const uint kMetaFreeStackBase = 16u;
static const uint kMetaUpdateQueueBase = 16u + kSurfelMaxCount;
static const uint kMetaRotateBitmapUints = kSurfelMaxCount / 32u;  // 1024 uints (32768 bits)
static const uint kMetaRotateBitmapBase = kMetaUpdateQueueBase + (kSurfelMaxUpdates - kMetaRotateBitmapUints);

// SurfelGpu::geomAndState.y flag bits:
// [0..4]=flags (bit4=keepProbing), [5..7]=sticky, [8..14]=raw sample/phase (0..63 immature, 64..67 mature phase 0..3),
// [15]=nearDynamic, [16..23]=sceneGenLow8, [24..31]=bodySlot.
static const uint kSurfelFlagActive = 1u;
static const uint kSurfelFlagDirty = 2u;
static const uint kSurfelFlagVisible = 4u;
static const uint kSurfelFlagHasValidIrr = 8u;
static const uint kSurfelFlagCosineMode = 16u;
static const uint kSurfelSampleMask = 0x7Fu;
static const uint kSurfelSampleMaxAge = 64u;
static const uint kSurfelFlagNearDynamic = 1u << 15u;

uint decodeSurfelSampleRaw(uint state) { return (state >> 8u) & kSurfelSampleMask; }
uint decodeSurfelSampleAge(uint state) { return min(decodeSurfelSampleRaw(state), kSurfelSampleMaxAge); }
uint decodeSurfelSamplePhase(uint state) { return decodeSurfelSampleRaw(state) & 3u; }
uint advanceSurfelSampleRaw(uint raw, bool reset) {
    if (reset) return 1u;
    return (raw < kSurfelSampleMaxAge) ? (raw + 1u) : (kSurfelSampleMaxAge + ((raw + 1u) & 3u));
}
uint packSurfelSampleRaw(uint state, uint raw) {
    return (state & ~(kSurfelSampleMask << 8u)) | ((raw & kSurfelSampleMask) << 8u);
}

// Spec 0362 (Wave 17B): Pre-clamp directional concentration, temporal instability, and observation-quality reliability.
static const float kSurfelRiskLumFloor = 0.002;
static const float kSurfelHalfMomentCap = 60000.0;

float computeSurfelDominance(float sumC, float sumC2, float maxC) {
    if (!isfinite(sumC) || !isfinite(sumC2) || !isfinite(maxC) || sumC <= 1e-5 || sumC2 <= 1e-10) return 0.0;
    float share = saturate(maxC / sumC);
    float nEff = (sumC * sumC) / sumC2;
    return max(smoothstep(0.35, 0.70, share), 1.0 - smoothstep(1.5, 4.0, nEff));
}

float computeSurfelInstability(float prevMean, float prevMeanSq, float rawLum) {
    if (!isfinite(prevMean) || !isfinite(prevMeanSq) || !isfinite(rawLum) ||
        prevMeanSq >= kSurfelHalfMomentCap) {
        return 1.0;
    }
    float pm = max(prevMean, 0.0);
    float ry = max(rawLum, 0.0);
    float sigma = sqrt(max(prevMeanSq - pm * pm, 0.0));
    float cv = sigma / max(pm, kSurfelRiskLumFloor);
    float jump = abs(ry - pm) / max(max(pm, ry), kSurfelRiskLumFloor);
    return max(smoothstep(0.20, 0.60, cv), smoothstep(0.15, 0.45, jump));
}

float computeSurfelReliability(float energyCoverage, float indepFrac, float safeOriginConf, uint newAge, float risk) {
    // Energy coverage (including valid ROMA backfill) keeps relGate hole-free while indepFrac & risk drive spatial contrast.
    float q = saturate((1.0 - 0.60 * saturate(risk)) * (0.50 + 0.50 * saturate(indepFrac)));
    float maturity = lerp(0.50, 1.00, saturate(float(max(newAge, 1u) - 1u) * (1.0 / 7.0)));
    return saturate(saturate(energyCoverage) * saturate(safeOriginConf) * maturity * q);
}

// Spec 0326 / ADR 0360: Dynamic rigid-body Surfel attachment constants & 128-byte table entry.
static const uint kSurfelMaxDynamicBodies = 255u;
static const uint kSurfelBodyFlagActive = 1u;
static const uint kSurfelBodyFlagMoved = 2u;
static const uint kSurfelBodyFlagRecycled = 4u;
static const uint kSurfelBodyFlagNewlyPromoted = 8u;
static const uint kSurfelFrameFlagHasNewlyPromoted = 16u;
static const uint kSurfelFrameFlagHasMotionVectors = 32u;

struct SurfelDynamicBodyGpu {
    float4 deltaRow0;
    float4 deltaRow1;
    float4 deltaRow2;
    float4 worldToLocalRow0;
    float4 worldToLocalRow1;
    float4 worldToLocalRow2;
    float4 localBoundsMinAndFlags;    // xyz = localMin, w = asfloat(flags)
    float4 localBoundsMaxAndMoveMag;  // xyz = localMax, w = moveMag
};

float3 transformPoint3x4(float4 r0, float4 r1, float4 r2, float3 p) {
    float4 p4 = float4(p, 1.0);
    return float3(dot(r0, p4), dot(r1, p4), dot(r2, p4));
}

float3 transformNormal3x3(float3 r0, float3 r1, float3 r2, float3 n) {
    float3 c0 = float3(r0.x, r1.x, r2.x);
    float3 c1 = float3(r0.y, r1.y, r2.y);
    float3 c2 = float3(r0.z, r1.z, r2.z);
    float3 k0 = cross(c1, c2);
    float3 k1 = cross(c2, c0);
    float3 k2 = cross(c0, c1);
    float det = dot(c0, k0);
    float3 outN = k0 * n.x + k1 * n.y + k2 * n.z;
    if (det < 0.0) outN = -outN;
    float len2 = dot(outN, outN);
    return (isfinite(len2) && len2 > 1e-12) ? (outN * rsqrt(len2)) : n;
}

bool pointInsideBodyObb(SurfelDynamicBodyGpu body, float3 worldPos, float3 worldN, out float outVolume) {
    outVolume = 1e30;
    float3 bMin = body.localBoundsMinAndFlags.xyz;
    float3 bMax = body.localBoundsMaxAndMoveMag.xyz;
    float3 size = max(bMax - bMin, float3(1e-4));
    float3 lp = transformPoint3x4(body.worldToLocalRow0, body.worldToLocalRow1, body.worldToLocalRow2, worldPos);
    float3 pad = float3(length(body.worldToLocalRow0.xyz),
                        length(body.worldToLocalRow1.xyz),
                        length(body.worldToLocalRow2.xyz)) * 0.025;
    if (any(lp < (bMin - pad)) || any(lp > (bMax + pad))) return false;

    // Outer-face inward-normal guard: reject static floor/wall surfels touching the exterior of thick OBBs.
    float3 ln = transformNormal3x3(body.worldToLocalRow0.xyz, body.worldToLocalRow1.xyz,
                                   body.worldToLocalRow2.xyz, worldN);
    float3 center = 0.5 * (bMin + bMax);
    float3 halfExt = 0.5 * size;
    float3 rel = lp - center;
    float3 faceTol = min(pad * 2.0, halfExt * 0.35 + 1e-4);
    if (halfExt.x > pad.x * 2.5) {
        if (rel.x <= -halfExt.x + faceTol.x && ln.x > 0.5) return false;
        if (rel.x >=  halfExt.x - faceTol.x && ln.x < -0.5) return false;
    }
    if (halfExt.y > pad.y * 2.5) {
        if (rel.y <= -halfExt.y + faceTol.y && ln.y > 0.5) return false;
        if (rel.y >=  halfExt.y - faceTol.y && ln.y < -0.5) return false;
    }
    if (halfExt.z > pad.z * 2.5) {
        if (rel.z <= -halfExt.z + faceTol.z && ln.z > 0.5) return false;
        if (rel.z >=  halfExt.z - faceTol.z && ln.z < -0.5) return false;
    }

    float detInv = abs(dot(body.worldToLocalRow0.xyz,
                           cross(body.worldToLocalRow1.xyz, body.worldToLocalRow2.xyz)));
    outVolume = (size.x * size.y * size.z) / max(detInv, 1e-6);
    return true;
}

uint findTightestDynamicBody(StructuredBuffer<SurfelDynamicBodyGpu> dynamicBodies, uint maxSlot,
                             float3 worldPos, float3 worldN) {
    uint bestSlot = 0u;
    float bestVol = 1e30;
    [loop]
    for (uint slot = 1u; slot <= maxSlot; ++slot) {
        SurfelDynamicBodyGpu body = dynamicBodies[slot];
        uint bFlags = asuint(body.localBoundsMinAndFlags.w);
        if ((bFlags & kSurfelBodyFlagActive) == 0u || (bFlags & kSurfelBodyFlagRecycled) != 0u) continue;
        float vol;
        if (pointInsideBodyObb(body, worldPos, worldN, vol) && vol < bestVol) {
            bestVol = vol;
            bestSlot = slot;
        }
    }
    return bestSlot;
}

bool isPointNearDynamicBody(StructuredBuffer<SurfelDynamicBodyGpu> dynamicBodies, uint maxSlot,
                            float3 worldPos, float marginMeters, bool includeSettledActive,
                            out bool outAnyMoved) {
    outAnyMoved = false;
    bool isNear = false;
    [loop]
    for (uint slot = 1u; slot <= maxSlot; ++slot) {
        SurfelDynamicBodyGpu body = dynamicBodies[slot];
        uint bFlags = asuint(body.localBoundsMinAndFlags.w);
        if ((bFlags & kSurfelBodyFlagActive) == 0u) continue;
        bool moved = (bFlags & (kSurfelBodyFlagMoved | kSurfelBodyFlagNewlyPromoted | kSurfelBodyFlagRecycled)) != 0u;
        if (moved) outAnyMoved = true;
        if (!moved && !includeSettledActive) continue;
        float3 bMin = body.localBoundsMinAndFlags.xyz;
        float3 bMax = body.localBoundsMaxAndMoveMag.xyz;
        float3 lp = transformPoint3x4(body.worldToLocalRow0, body.worldToLocalRow1, body.worldToLocalRow2, worldPos);
        float3 pad = float3(length(body.worldToLocalRow0.xyz),
                            length(body.worldToLocalRow1.xyz),
                            length(body.worldToLocalRow2.xyz)) * marginMeters;
        if (all(lp >= (bMin - pad)) && all(lp <= (bMax + pad))) {
            isNear = true;
        }
    }
    return isNear;
}

// 64-byte persistent world-space Surfel (4 x uint4 for coalesced fragment/compute access).
struct SurfelGpu {
    float4 posAndRadius;        // xyz = worldPos, w = worldRadius (<= 0 inactive)
    uint4  geomAndState;        // x = octNormal16(geoN), y = flags|sticky[5..7]|samples[8..15]|sceneGen[16..23],
                                // z = lastVisibleFrame, w = lastLitFrame
    uint4  irradianceAndStats;  // xy = half4(irr.rgb, reliability), z = half2(meanLum, meanLumSq),
                                // w = bentOctX8 | (bentOctY8<<8) | (bentAo8<<16) | (safeOriginConf8<<24) (Spec 0342)
    float4 originAndPad;        // xyz = cached BOM-checked safe ray origin, w = asfloat(litVersion)
};

// Spec 0342 / ADR 0376 D1: zero-VRAM bent normal (8+8 oct) + local contact AO (8) + safeOriginConf (8) packing.
uint packSurfelBentAndConf(float3 bentN, float bentAo, float safeOriginConf) {
    float2 uv = saturate(octEncode(bentN));
    uint bx = uint(clamp(round(uv.x * 255.0), 0.0, 255.0));
    uint by = uint(clamp(round(uv.y * 255.0), 0.0, 255.0));
    uint ao = uint(clamp(round(saturate(bentAo) * 255.0), 0.0, 255.0));
    uint sc = uint(clamp(round(saturate(safeOriginConf) * 255.0), 0.0, 255.0));
    return bx | (by << 8u) | (ao << 16u) | (sc << 24u);
}

uint updateSurfelSafeOriginConf(uint packed, float safeOriginConf) {
    uint sc = uint(clamp(round(saturate(safeOriginConf) * 255.0), 0.0, 255.0));
    return (packed & 0x00FFFFFFu) | (sc << 24u);
}

uint surfelStableKeyMix(uint h, uint v) {
    h ^= v + 0x9E3779B9u + (h << 6u) + (h >> 2u);
    h ^= h >> 16u;
    h *= 0x7FEB352Du;
    h ^= h >> 15u;
    h *= 0x846CA68Bu;
    return h ^ (h >> 16u);
}

// Spec 0391 / ADR 0416 D3: sequential multiply-xorshift spatial+normal key (zero slot-ID dependence, no XOR symmetry).
uint surfelStableKey(float3 pos, uint packedNormal) {
    int3 q = int3(round(pos * 100.0));  // 1 cm quantized world grid
    uint h = surfelStableKeyMix(0xA511E9B3u, asuint(q.x));
    h = surfelStableKeyMix(h, asuint(q.y));
    h = surfelStableKeyMix(h, asuint(q.z));
    return surfelStableKeyMix(h, packedNormal);
}

float3 unpackSurfelBentNormal(uint packed) {
    float2 uv = float2(float(packed & 0xFFu), float((packed >> 8u) & 0xFFu)) * (1.0 / 255.0);
    return octDecode(uv);
}

float unpackSurfelBentAo(uint packed) {
    return float((packed >> 16u) & 0xFFu) * (1.0 / 255.0);
}

float unpackSurfelSafeOriginConf(uint packed) {
    return float((packed >> 24u) & 0xFFu) * (1.0 / 255.0);
}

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

// Conservative backface & sub-pixel clutter filter shared by surfel_maintain and surfel_bin_scatter.
bool surfelPassesBackfaceAndSizeCull(SurfelParams sp, float3 worldPos, float radius, float3 sN, float zView) {
    float3 toCam = sp.camWorldPosAndBias.xyz - worldPos;
    float dist = length(toCam);
    if (dot(sN, toCam) < (-0.85 * dist - radius)) return false;
    float invProjY = abs(sp.projection.y) > 1e-6 ? abs(1.0 / sp.projection.y) : 1.0;
    float projPx = 0.5 * float(sp.screenAndTiles.y) * (radius * invProjY / max(zView, 0.05));
    return projPx >= 1.5;
}

bool surfelDiskOverlapsTile(float2 centerPx, float2 halfPx, int tx, int ty) {
    float2 tileMin = float2(float(tx * 16), float(ty * 16));
    float2 tileMax = tileMin + float2(16.0, 16.0);
    float2 closest = clamp(centerPx, tileMin, tileMax);
    float2 rel = (closest - centerPx) / max(halfPx, float2(1.0, 1.0));
    return dot(rel, rel) <= 1.08;
}

bool surfelOverlapsTileDepth(uint zMinBits, uint zMaxBits, uint depthMask, uint validFlag, float zView, float halfDepth) {
    if (validFlag == 0u || depthMask == 0u) return false;
    float zMin = asfloat(zMinBits);
    float zMax = asfloat(zMaxBits);
    float pad = max(0.02 * zMin, 0.02);
    float sMin = zView - halfDepth - pad;
    float sMax = zView + halfDepth + pad;
    if (sMax < zMin || sMin > zMax) return false;
    float span = zMax - zMin;
    if (span < 1e-3) return true;
    uint b0 = uint(clamp(floor((sMin - zMin) / span * 32.0), 0.0, 31.0));
    uint b1 = uint(clamp(floor((sMax - zMin) / span * 32.0), 0.0, 31.0));
    uint width = b1 - b0 + 1u;
    uint sMask = (width >= 32u) ? 0xFFFFFFFFu : (((1u << width) - 1u) << b0);
    return (depthMask & sMask) != 0u;
}

// Deterministic conservative sphere -> 16x16 screen-tile rect + pixel bounds shared by maintain & scatter.
bool computeSurfelTileBoundsDetailed(SurfelParams sp, float3 worldPos, float radius,
                                     out int2 outTileMin, out int2 outTileMax,
                                     out float2 outCenterPx, out float2 outHalfPx, out float outZView) {
    outTileMin = int2(0, 0);
    outTileMax = int2(-1, -1);
    outCenterPx = float2(0.0, 0.0);
    outHalfPx = float2(1.0, 1.0);
    outZView = 0.0;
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
    outCenterPx = (ndcCenter * 0.5 + 0.5) * extentF;
    outHalfPx = max(halfNdc * 0.5 * extentF, float2(1.0, 1.0));
    outZView = zView;
    return true;
}

bool computeSurfelTileBounds(SurfelParams sp, float3 worldPos, float radius,
                             out int2 outTileMin, out int2 outTileMax) {
    float2 cPx, hPx;
    float zV;
    return computeSurfelTileBoundsDetailed(sp, worldPos, radius, outTileMin, outTileMax, cPx, hPx, zV);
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
// Also reconstructs C1-blended Bent Normal + local contact AO from already-fetched irrStats.w (Spec 0342 / ADR 0376 D1).
float4 evaluateSurfelIrradiance(StructuredBuffer<uint> tileIndexBuf, StructuredBuffer<uint4> surfelPoolBuf,
                                int2 pixel, float3 worldPos, float3 pixelGeoN, float3 shadingN, float viewDepth,
                                out float outBlendScale, out float3 outBentNormal, out float outBentAo) {
    outBentNormal = pixelGeoN;
    outBentAo = 1.0;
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

    uint pixLogZ = encodeSurfelLogDepth8(viewDepth, false);
    float3 sumIrr = float3(0.0);
    float3 sumBentDir = float3(0.0);
    float sumBentAo = 0.0;
    float sumW = 0.0;
    float sumGeomW = 0.0;

    [loop]
    for (uint k = 0u; k < count; ++k) {
        uint entry = tileIndexBuf[listBase + offset + k];
        uint zMinQ = (entry >> 16u) & 0xFFu;
        uint zMaxQ = (entry >> 24u) & 0xFFu;
        if (pixLogZ < zMinQ || pixLogZ > zMaxQ) continue;
        uint surfelId = entry & 0xFFFFu;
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

        float planeW = saturate((planeTol - planeErr) / (0.75 * planeTol));
        float normW = saturate((nDot - 0.55) * (1.0 / 0.35));
        float shadeGate = saturate(dot(shadingN, sN) * (1.0 / 0.45));
        float geomW = (kern * kern) * planeW * normW * (0.25 + 0.75 * shadeGate);
        if (geomW <= 1e-6) continue;

        uint4 irrStats = surfelPoolBuf[baseU4 + 2u];
        float4 irrRel = unpackHalf4(irrStats.xy);
        float rel = saturate(irrRel.a);
        if (rel <= 1e-4) continue;

        float w = geomW * rel;
        sumIrr += irrRel.rgb * w;
        float sBentAo = unpackSurfelBentAo(irrStats.w);
        float3 sBentN = unpackSurfelBentNormal(irrStats.w);
        sumBentDir += sBentN * (max(sBentAo, 0.05) * w);
        sumBentAo += sBentAo * w;
        sumW += w;
        sumGeomW += geomW;
    }

    if (sumW <= 1e-6 || sumGeomW <= 1e-6) return float4(0.0);
    // Decouple geometric coverage from reliability amplitude so covered patches stay flat ws=1.0 (no polka-dots
    // and full wave-coherent WorldProbe early-out in DeferredResolve).
    float avgRel = sumW / sumGeomW;
    float relGate = saturate((avgRel - 0.04) * (1.0 / 0.18));
    float supportConf = saturate(sumGeomW * coverageGain) * relGate;
    if (overflowed) supportConf *= 0.75;
    float bentLen2 = dot(sumBentDir, sumBentDir);
    outBentNormal = (isfinite(bentLen2) && bentLen2 > 1e-8) ? (sumBentDir * rsqrt(bentLen2)) : pixelGeoN;
    outBentAo = saturate(sumBentAo / sumW);
    return float4(max(sumIrr / sumW, float3(0.0)), supportConf);
}

#endif

// Shared GPU structures and octahedral/FP16 helpers for ROMA + World Probe GI (Spec 0260 / ADR 0297).
#ifndef ATLANTIS_ROMA_COMMON_SLANG
#define ATLANTIS_ROMA_COMMON_SLANG

static const float kRomaPi = 3.14159265358979323846;
static const uint kWorldProbeFlagHasFarField = 16u;  // Spec 0352 / ADR 0386 D1: paramsBuf[8] + probeSlots tail active

struct RomaAxisGpu {
    float4 uAndDu;         // xyz = u, w = du
    float4 vAndDv;         // xyz = v, w = dv
    float4 wAndDw;         // xyz = w, w = dw
    float4 centerAndHalf;  // xyz = volumeCenter, w = volumeHalfExtent
};

struct RomaRotatePush {
    uint resolution;
    uint wordsPerColumn;
    uint axisMask;
    uint flags;                // bit 0: dualZ (1 = ROMA-2Z, 0 = ROMA-1Z), bit 1: dirtyAabbActive (Spec 0339)
    float4 halfExtentsAndPad;  // xyz = volumeHalfExtents (<=0 falls back to axis.centerAndHalf.w)
    float4 dirtyMinAndPad;     // xyz = dirty world AABB min (padded by 1 voxel)
    float4 dirtyMaxAndPad;     // xyz = dirty world AABB max (padded by 1 voxel)
};

struct CornellRectGpu {
    float4 centerAndHalfU;
    float4 uAndHalfV;
    float4 vAndSurfaceId;   // w = asfloat(surfaceId)
    float4 normalAndFlags;  // w = asfloat(flags); bit 0 = ceiling emitter face
    float4 albedoAndPad;
};

struct WorldProbeSlot {
    uint2 irradiance[36];      // 6x6 oct RGBA16F (rgb = linear E, a = confidence)
    uint distanceMoments[64];  // 8x8 oct RG16F (r = mean s, g = mean s^2)
    float4 posAndFlags;        // xyz = probePos, w = asfloat(flags: bit0=active, bit1=validHistory)
    uint4 state;               // x = lastUpdateFrame, y = lightingVersion, z = asuint(validCoverage), w = packed 6-face skyVis (Spec 0320)
};

struct WorldProbeParams {
    float4 gridOriginAndSpacing;      // xyz = gridOrigin, w = spacing
    uint4 gridDimsAndTotal;           // xyz = (gx, gy, gz), w = totalSlots
    float4 volumeCenterAndHalf;       // xyz = bomCenter, w = bomHalfExtent (max half extent)
    uint4 romaInfo;                   // x = resolution, y = wordsPerColumn, z = surfaceRectCount, w = atlasRes (Cornell) or slotOffset (surface-cache)
    float4 emitterCenterAndHalfU;     // xyz = lightCenter, w = halfU
    float4 emitterUAndHalfV;          // xyz = lightU, w = halfV
    float4 emitterVAndScale;          // xyz = lightV, w = lightIntensityScale
    float4 probeTuning;               // x = dMax, y = momentExponent, z = chebyshevGamma, w = varianceFloor
    float4 biasAndTemporal;           // x = normalBias, y = viewBias, z = temporalBlend, w = constantOverride (<0 off)
    uint4 frameState;                 // x = frameIndex, y = lightingVersion, z = updateStride, w = updatePhase
    float4 volumeHalfExtentsAndBeta;  // xyz = volumeHalfExtents, w = multiBounceBeta (0 = single-bounce)
    uint4 surfaceCacheInfo;           // x = surfaceRecordCount, y = hasSkyEnv, z = traceMode (0=ROMA,1=DDA),
                                      // w = flags: bit0=screenProbe, bit1=carryOverRefresh, bit2=hasFarCascade, bits[8..31]=int8x3 scrollShift
};

int decodeSignedByte(uint byteVal) {
    int v = int(byteVal & 0xFFu);
    return (v >= 128) ? (v - 256) : v;
}

int3 decodeProbeScrollShift(uint surfaceCacheFlags) {
    return int3(decodeSignedByte(surfaceCacheFlags >> 8u),
                decodeSignedByte(surfaceCacheFlags >> 16u),
                decodeSignedByte(surfaceCacheFlags >> 24u));
}

// Spec 0265 / ADR 0302 D2 & Spec 0363 / ADR 0396 D2: 16-byte static occupied-voxel record + 4-byte RGB9E5 lit radiance.
static const uint kSurfaceVoxelFlagPureGiCard = 4u;

struct SurfaceVoxelStatic {
    uint octNormal;         // packOctNormal16(geometricNormal)
    uint albedoAndFlags;    // R8 | (G8<<8) | (B8<<16) | (flags<<24): bit0=doubleSided, bit1=conflict, bit2=pureGiCard
    uint emissiveRgb9e5;    // RGB9E5 linear emissive exitance
    uint packedVoxelCoord;  // x | (y<<8) | (z<<16) | (conf8<<24)
};

// Spec 0263 / ADR 0300: 48-byte Screen Probe anchor (16x16 tile, 0.747 MiB double-buffered @ 1080p).
struct ScreenProbeAnchor {
    float4 worldPosAndDepth;   // xyz = worldPos, w = viewDepth (<= 0 invalid)
    uint2 normalAndSurface;    // x = packOctNormal16(worldN), y = matClass | (pxOff << 8) | (valid << 16)
    uint2 irradianceAndConf;   // RGBA16F (rgb = linear Escreen, a = Cs)
    uint2 lumMoments;          // x = RG16F(meanLum, meanLumSq), y = asuint(rayCoverage)
    uint2 ageAndVersion;       // x = historyAgeFrames, y = lightingVersion
};

struct ScreenProbeParams {
    float4x4 viewMatrix;            // world -> view (upper 3x3 transpose maps view -> world)
    float4x4 prevViewProj;          // world -> prev clip for anchor reprojection
    float4 projection;              // {1/p[0], 1/p[5], p[10], p[14]}
    float4 camWorldPosAndBias;      // xyz = cameraWorldPosition, w = rayOriginBias (1.5h)
    uint4 screenAndTiles;           // {width, height, tilesX, tilesY}
    uint4 rayAndHistory;            // {rayCount (8|16), frameIndex, historyValid, lightingVersion}
    float4 temporalAndFilter;       // {temporalBlend, planeTolBase, normalCosMin, constantOverride (<0 off)}
    float4 projectionOffsetAndPad;  // {p[8], p[9], screenBlendScale, pad}
};

// Core Vulkan 1.0 FP16 pack/unpack via GLSL.std.450 PackHalf2x16/UnpackHalf2x16 (OpCapability Shader only).
uint packHalf2(float2 v) {
    return packHalf2x16(clamp(v, float2(-65504.0), float2(65504.0)));
}

float2 unpackHalf2(uint bits) {
    return unpackHalf2x16ToFloat(bits);
}

uint2 packHalf4(float4 v) {
    return uint2(packHalf2(v.xy), packHalf2(v.zw));
}

float4 unpackHalf4(uint2 bits) {
    return float4(unpackHalf2(bits.x), unpackHalf2(bits.y));
}

uint packOctNormal16(float3 n) {
    float2 uv = saturate(octEncode(n));
    uint x = uint(round(uv.x * 65535.0));
    uint y = uint(round(uv.y * 65535.0));
    return (x & 0xFFFFu) | ((y & 0xFFFFu) << 16u);
}

float3 unpackOctNormal16(uint bits) {
    float2 uv = float2(float(bits & 0xFFFFu), float(bits >> 16u)) / 65535.0;
    return octDecode(uv);
}

float2 octEncode(float3 n) {
    float invL1 = 1.0 / max(abs(n.x) + abs(n.y) + abs(n.z), 1e-6);
    float2 p = n.xy * invL1;
    if (n.z < 0.0) {
        float2 s = float2(p.x >= 0.0 ? 1.0 : -1.0, p.y >= 0.0 ? 1.0 : -1.0);
        p = (1.0 - abs(p.yx)) * s;
    }
    return p * 0.5 + 0.5;
}

float3 octDecode(float2 uv) {
    float2 f = uv * 2.0 - 1.0;
    float3 n = float3(f.x, f.y, 1.0 - abs(f.x) - abs(f.y));
    if (n.z < 0.0) {
        float2 s = float2(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0);
        n.xy = (1.0 - abs(n.yx)) * s;
    }
    return normalize(n);
}

int2 wrapOctCoord(int2 p, int dim) {
    int last = dim - 1;
    bool outX = (p.x < 0 || p.x >= dim);
    bool outY = (p.y < 0 || p.y >= dim);
    int cx = clamp(p.x, 0, last);
    int cy = clamp(p.y, 0, last);
    int rx = outY ? (outX ? (p.x < 0 ? last : 0) : (last - cx)) : cx;
    int ry = outX ? (outY ? (p.y < 0 ? last : 0) : (last - cy)) : cy;
    return int2(rx, ry);
}

float4 sampleProbeIrradiance(StructuredBuffer<WorldProbeSlot> slots, uint slotIndex, float3 dir) {
    float2 uv = octEncode(dir);
    float2 coord = uv * 6.0 - 0.5;
    int2 i0 = int2(floor(coord));
    float2 frac = coord - float2(i0);
    int2 c00 = wrapOctCoord(i0, 6);
    int2 c10 = wrapOctCoord(i0 + int2(1, 0), 6);
    int2 c01 = wrapOctCoord(i0 + int2(0, 1), 6);
    int2 c11 = wrapOctCoord(i0 + int2(1, 1), 6);
    float4 v00 = unpackHalf4(slots[slotIndex].irradiance[c00.y * 6 + c00.x]);
    float4 v10 = unpackHalf4(slots[slotIndex].irradiance[c10.y * 6 + c10.x]);
    float4 v01 = unpackHalf4(slots[slotIndex].irradiance[c01.y * 6 + c01.x]);
    float4 v11 = unpackHalf4(slots[slotIndex].irradiance[c11.y * 6 + c11.x]);
    return lerp(lerp(v00, v10, frac.x), lerp(v01, v11, frac.x), frac.y);
}

float2 sampleProbeMoments(StructuredBuffer<WorldProbeSlot> slots, uint slotIndex, float3 dir) {
    float2 uv = octEncode(dir);
    float2 coord = uv * 8.0 - 0.5;
    int2 i0 = int2(floor(coord));
    float2 frac = coord - float2(i0);
    int2 c00 = wrapOctCoord(i0, 8);
    int2 c10 = wrapOctCoord(i0 + int2(1, 0), 8);
    int2 c01 = wrapOctCoord(i0 + int2(0, 1), 8);
    int2 c11 = wrapOctCoord(i0 + int2(1, 1), 8);
    float2 v00 = unpackHalf2(slots[slotIndex].distanceMoments[c00.y * 8 + c00.x]);
    float2 v10 = unpackHalf2(slots[slotIndex].distanceMoments[c10.y * 8 + c10.x]);
    float2 v01 = unpackHalf2(slots[slotIndex].distanceMoments[c01.y * 8 + c01.x]);
    float2 v11 = unpackHalf2(slots[slotIndex].distanceMoments[c11.y * 8 + c11.x]);
    return lerp(lerp(v00, v10, frac.x), lerp(v01, v11, frac.x), frac.y);
}

uint packRgb9e5(float3 rgb) {
    float3 c = clamp(max(rgb, float3(0.0)), float3(0.0), float3(65408.0));
    float maxC = max(c.r, max(c.g, c.b));
    if (maxC <= 1e-7) return 0u;
    int expShared = clamp(max(-16, int(floor(log2(maxC)))) + 16, 0, 31);
    float denom = exp2(float(expShared - 24));
    int maxM = int(floor(maxC / denom + 0.5));
    if (maxM == 512 && expShared < 31) {
        expShared += 1;
        denom *= 2.0;
    }
    uint rm = min(uint(floor(c.r / denom + 0.5)), 511u);
    uint gm = min(uint(floor(c.g / denom + 0.5)), 511u);
    uint bm = min(uint(floor(c.b / denom + 0.5)), 511u);
    return rm | (gm << 9u) | (bm << 18u) | (uint(expShared) << 27u);
}

float3 unpackRgb9e5(uint bits) {
    int expShared = int((bits >> 27u) & 31u);
    float scale = exp2(float(expShared - 24));
    return float3(float(bits & 511u), float((bits >> 9u) & 511u), float((bits >> 18u) & 511u)) * scale;
}

float3 unpackRgb8(uint bits) {
    return float3(float(bits & 0xFFu), float((bits >> 8u) & 0xFFu), float((bits >> 16u) & 0xFFu)) / 255.0;
}

float2 sampleProbeMomentsNearest(StructuredBuffer<WorldProbeSlot> slots, uint slotIndex, float3 dir) {
    float2 uv = octEncode(dir);
    int2 c = clamp(int2(floor(uv * 8.0)), int2(0), int2(7));
    return unpackHalf2(slots[slotIndex].distanceMoments[c.y * 8 + c.x]);
}

float4 evaluateWorldProbeIrradiance(StructuredBuffer<WorldProbeSlot> probeSlots, WorldProbeParams params,
                                    uint slotOffset, float3 worldPos, float3 worldN, float3 viewDir,
                                    bool fastFar = false) {
    float spacing = max(params.gridOriginAndSpacing.w, 1e-4);
    float3 gridOrigin = params.gridOriginAndSpacing.xyz;
    int3 dims = int3(params.gridDimsAndTotal.xyz);
    if (dims.x <= 1 || dims.y <= 1 || dims.z <= 1) return float4(0.0);

    float3 biasedPos = worldPos + worldN * params.biasAndTemporal.x + viewDir * params.biasAndTemporal.y;
    float3 gridCoord = (biasedPos - gridOrigin) / spacing;
    float3 maxGrid = float3(dims - 1);

    float3 over = max(max(-gridCoord, gridCoord - maxGrid), float3(0.0));
    float maxOver = max(over.x, max(over.y, over.z));
    float domainFade = saturate(1.0 - max(maxOver - 0.5, 0.0) / 1.5);
    if (domainFade <= 0.0) return float4(0.0);

    float3 clampedCoord = clamp(gridCoord, float3(0.0), maxGrid - 1e-4);
    int3 baseCell = int3(floor(clampedCoord));
    float3 alpha = clampedCoord - float3(baseCell);

    float dMax = max(params.probeTuning.x, 1e-3);
    float gamma = max(params.probeTuning.z, 0.5);
    float varianceFloor = max(params.probeTuning.w, 1e-5);

    float2 irrUv = octEncode(worldN);
    float2 irrCoord = irrUv * 6.0 - 0.5;
    int2 irrI0 = int2(floor(irrCoord));
    float2 irrFrac = irrCoord - float2(irrI0);
    int2 ic00 = wrapOctCoord(irrI0, 6);
    int2 ic10 = wrapOctCoord(irrI0 + int2(1, 0), 6);
    int2 ic01 = wrapOctCoord(irrI0 + int2(0, 1), 6);
    int2 ic11 = wrapOctCoord(irrI0 + int2(1, 1), 6);
    uint iIdx00 = uint(ic00.y * 6 + ic00.x);
    uint iIdx10 = uint(ic10.y * 6 + ic10.x);
    uint iIdx01 = uint(ic01.y * 6 + ic01.x);
    uint iIdx11 = uint(ic11.y * 6 + ic11.x);

    float3 sumIrr = float3(0.0);
    float sumWeight = 0.0;
    float sumValidSlotWeight = 0.0;

    for (int i = 0; i < 8; ++i) {
        int3 off = int3(i & 1, (i >> 1) & 1, (i >> 2) & 1);
        float3 trilin3 = lerp(1.0 - alpha, alpha, float3(off));
        float trilin = trilin3.x * trilin3.y * trilin3.z;
        if (trilin <= 1e-6) continue;

        int3 cell = clamp(baseCell + off, int3(0), dims - 1);
        uint slotIdx = slotOffset + uint(cell.x + dims.x * (cell.y + dims.y * cell.z));
        float4 posAndFlags = probeSlots[slotIdx].posAndFlags;
        uint flags = asuint(posAndFlags.w);
        if ((flags & 3u) != 3u) continue;

        float3 probePos = posAndFlags.xyz;
        float3 toPoint = biasedPos - probePos;
        float dist = length(toPoint);
        float3 probeToPoint = dist > 1e-5 ? (toPoint / dist) : -worldN;

        float3 toProbe = -probeToPoint;
        float normalFacing = pow(saturate(dot(worldN, toProbe) * 0.5 + 0.5), 2.0) + 0.05;

        float r = saturate(dist / dMax);
        float2 mom = fastFar ? sampleProbeMomentsNearest(probeSlots, slotIdx, probeToPoint)
                             : sampleProbeMoments(probeSlots, slotIdx, probeToPoint);
        float vis = 1.0;
        if (r > mom.x) {
            float variance = max(mom.y - mom.x * mom.x, varianceFloor);
            float diff = r - mom.x;
            vis = variance / (variance + diff * diff);
        }
        float visW = pow(saturate(vis), gamma);
        float baseW = trilin * normalFacing * visW;
        if (fastFar && baseW <= 1e-3) {
            sumValidSlotWeight += trilin;
            continue;
        }

        float4 v00 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx00]);
        float4 v10 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx10]);
        float4 v01 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx01]);
        float4 v11 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx11]);
        float4 irrAndConf = lerp(lerp(v00, v10, irrFrac.x), lerp(v01, v11, irrFrac.x), irrFrac.y);
        float w = baseW * saturate(irrAndConf.a);
        sumIrr += irrAndConf.rgb * w;
        sumWeight += w;
        sumValidSlotWeight += trilin * saturate(irrAndConf.a);
    }

    if (sumWeight <= 1e-6) return float4(0.0);
    return float4(max(sumIrr / sumWeight, float3(0.0)), saturate(sumValidSlotWeight * domainFade));
}

// Spec 0320 / ADR 0354: Single call-site Near (16m) + Far (64m) dual-cascade diffuse irradiance lookup.
float4 evaluateWorldProbeDualCascade(StructuredBuffer<WorldProbeParams> probeParamsBuf,
                                     StructuredBuffer<WorldProbeSlot> probeSlots,
                                     float3 worldPos, float3 worldN, float3 viewDir) {
    WorldProbeParams wp = probeParamsBuf[0];
    bool hasFar = (wp.surfaceCacheInfo.w & 4u) != 0u;
    uint firstCascade = 0u;
    uint lastCascade = 0u;
    if (hasFar) {
        float3 biasedNear = worldPos + worldN * wp.biasAndTemporal.x + viewDir * wp.biasAndTemporal.y;
        float3 gcNear = (biasedNear - wp.gridOriginAndSpacing.xyz) / max(wp.gridOriginAndSpacing.w, 1e-4);
        float3 overNear = max(max(-gcNear, gcNear - float3(int3(wp.gridDimsAndTotal.xyz) - 1)), float3(0.0));
        float nearGeo = saturate(1.0 - max(max(overNear.x, max(overNear.y, overNear.z)) - 0.5, 0.0) / 1.5);
        firstCascade = (nearGeo > 0.001) ? 0u : 1u;
        lastCascade = (nearGeo < 0.999) ? 1u : 0u;
    }
    float4 worldIrr = float4(0.0);
    [loop]
    for (uint c = firstCascade; c <= lastCascade; ++c) {
        WorldProbeParams cp = (c == 0u) ? wp : probeParamsBuf[1];
        uint slotOff = (c == 0u) ? 0u : wp.gridDimsAndTotal.w;
        float4 cIrr = evaluateWorldProbeIrradiance(probeSlots, cp, slotOff, worldPos, worldN, viewDir, c != 0u);
        if (c == 0u) {
            worldIrr = cIrr;
        } else {
            float farW = (1.0 - worldIrr.a) * cIrr.a;
            float combW = worldIrr.a + farW;
            if (combW > 1e-6) {
                worldIrr = float4((worldIrr.rgb * worldIrr.a + cIrr.rgb * farW) / combW, saturate(combW));
            }
        }
    }
    return worldIrr;
}

// Spec 0320 / ADR 0354: Single-cascade directional reflection radiance (E(R)/pi) + directional sky occlusion along R.
// Surface bias and Chebyshev visibility use surfaceN; octahedral irradiance & sky occlusion sample reflDir.
float4 evaluateWorldProbeReflectionCascade(StructuredBuffer<WorldProbeSlot> probeSlots, WorldProbeParams params,
                                           uint slotOffset, float3 worldPos, float3 surfaceN, float3 reflDir,
                                           float3 viewDir, bool fastFar, out float outOcc) {
    outOcc = 0.0;
    float spacing = max(params.gridOriginAndSpacing.w, 1e-4);
    float3 gridOrigin = params.gridOriginAndSpacing.xyz;
    int3 dims = int3(params.gridDimsAndTotal.xyz);
    if (dims.x <= 1 || dims.y <= 1 || dims.z <= 1) return float4(0.0);

    float3 biasedPos = worldPos + surfaceN * params.biasAndTemporal.x + viewDir * params.biasAndTemporal.y;
    float3 gridCoord = (biasedPos - gridOrigin) / spacing;
    float3 maxGrid = float3(dims - 1);

    float3 over = max(max(-gridCoord, gridCoord - maxGrid), float3(0.0));
    float maxOver = max(over.x, max(over.y, over.z));
    float domainFade = saturate(1.0 - max(maxOver - 0.5, 0.0) / 1.5);
    if (domainFade <= 0.0) return float4(0.0);

    float3 clampedCoord = clamp(gridCoord, float3(0.0), maxGrid - 1e-4);
    int3 baseCell = int3(floor(clampedCoord));
    float3 alpha = clampedCoord - float3(baseCell);

    float dMax = max(params.probeTuning.x, 1e-3);
    float gamma = max(params.probeTuning.z, 0.5);
    float varianceFloor = max(params.probeTuning.w, 1e-5);

    float2 irrUv = octEncode(reflDir);
    float2 irrCoord = irrUv * 6.0 - 0.5;
    int2 irrI0 = int2(floor(irrCoord));
    float2 irrFrac = irrCoord - float2(irrI0);
    int2 ic00 = wrapOctCoord(irrI0, 6);
    int2 ic10 = wrapOctCoord(irrI0 + int2(1, 0), 6);
    int2 ic01 = wrapOctCoord(irrI0 + int2(0, 1), 6);
    int2 ic11 = wrapOctCoord(irrI0 + int2(1, 1), 6);
    uint iIdx00 = uint(ic00.y * 6 + ic00.x);
    uint iIdx10 = uint(ic10.y * 6 + ic10.x);
    uint iIdx01 = uint(ic01.y * 6 + ic01.x);
    uint iIdx11 = uint(ic11.y * 6 + ic11.x);
    float3 reflSq = reflDir * reflDir;
    uint xShift = reflDir.x >= 0.0 ? 0u : 5u;
    uint yShift = reflDir.y >= 0.0 ? 10u : 15u;
    uint zShift = reflDir.z >= 0.0 ? 20u : 25u;

    float3 sumRad = float3(0.0);
    float sumOcc = 0.0;
    float sumWeight = 0.0;
    float sumValidSlotWeight = 0.0;

    for (int i = 0; i < 8; ++i) {
        int3 off = int3(i & 1, (i >> 1) & 1, (i >> 2) & 1);
        float3 trilin3 = lerp(1.0 - alpha, alpha, float3(off));
        float trilin = trilin3.x * trilin3.y * trilin3.z;
        if (trilin <= 1e-6) continue;

        int3 cell = clamp(baseCell + off, int3(0), dims - 1);
        uint slotIdx = slotOffset + uint(cell.x + dims.x * (cell.y + dims.y * cell.z));
        float4 posAndFlags = probeSlots[slotIdx].posAndFlags;
        uint flags = asuint(posAndFlags.w);
        if ((flags & 3u) != 3u) continue;

        float3 probePos = posAndFlags.xyz;
        float3 toPoint = biasedPos - probePos;
        float dist = length(toPoint);
        float3 probeToPoint = dist > 1e-5 ? (toPoint / dist) : -surfaceN;
        float normalFacing = pow(saturate(dot(surfaceN, -probeToPoint) * 0.5 + 0.5), 2.0) + 0.05;

        float r = saturate(dist / dMax);
        float2 mom = fastFar ? sampleProbeMomentsNearest(probeSlots, slotIdx, probeToPoint)
                             : sampleProbeMoments(probeSlots, slotIdx, probeToPoint);
        float vis = 1.0;
        if (r > mom.x) {
            float variance = max(mom.y - mom.x * mom.x, varianceFloor);
            float diff = r - mom.x;
            vis = variance / (variance + diff * diff);
        }
        float visW = pow(saturate(vis), gamma);
        float baseW = trilin * normalFacing * visW;
        if (fastFar && baseW <= 1e-3) {
            sumValidSlotWeight += trilin;
            continue;
        }

        float4 v00 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx00]);
        float4 v10 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx10]);
        float4 v01 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx01]);
        float4 v11 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx11]);
        float4 irrAndConf = lerp(lerp(v00, v10, irrFrac.x), lerp(v01, v11, irrFrac.x), irrFrac.y);
        float w = baseW * saturate(irrAndConf.a);
        float2 reflMom = sampleProbeMomentsNearest(probeSlots, slotIdx, reflDir);
        float slotOcc = smoothstep(0.94, 0.52, saturate(reflMom.x));
        uint skyState = probeSlots[slotIdx].state.w;
        if ((skyState & (1u << 30u)) != 0u) {
            float vx = float((skyState >> xShift) & 31u) / 31.0;
            float vy = float((skyState >> yShift) & 31u) / 31.0;
            float vz = float((skyState >> zShift) & 31u) / 31.0;
            float skyVis = saturate(reflSq.x * vx + reflSq.y * vy + reflSq.z * vz);
            slotOcc = max(slotOcc, saturate(1.0 - skyVis));
        }
        sumRad += (irrAndConf.rgb / kRomaPi) * w;
        sumOcc += slotOcc * w;
        sumWeight += w;
        sumValidSlotWeight += trilin * saturate(irrAndConf.a);
    }

    if (sumWeight <= 1e-6) return float4(0.0);
    outOcc = saturate(sumOcc / sumWeight);
    return float4(max(sumRad / sumWeight, float3(0.0)), saturate(sumValidSlotWeight * domainFade));
}

float3 evaluateFarFieldRayEscape(StructuredBuffer<WorldProbeParams> probeParamsBuf,
                                 StructuredBuffer<WorldProbeSlot> probeSlots,
                                 float3 rayOrigin, float3 dir, float3 skyRad, out float outEscapedSky);

// Spec 0320 / ADR 0354: Dual-cascade directional reflection radiance + sky-IBL local occlusion in [0, 1].
float4 evaluateWorldProbeDualCascadeReflection(StructuredBuffer<WorldProbeParams> probeParamsBuf,
                                               StructuredBuffer<WorldProbeSlot> probeSlots,
                                               float3 worldPos, float3 surfaceN, float3 reflDir, float3 viewDir,
                                               out float outLocalOcc) {
    WorldProbeParams wp = probeParamsBuf[0];
    bool hasFar = (wp.surfaceCacheInfo.w & 4u) != 0u;
    uint firstCascade = 0u;
    uint lastCascade = 0u;
    if (hasFar) {
        float3 biasedNear = worldPos + surfaceN * wp.biasAndTemporal.x + viewDir * wp.biasAndTemporal.y;
        float3 gcNear = (biasedNear - wp.gridOriginAndSpacing.xyz) / max(wp.gridOriginAndSpacing.w, 1e-4);
        float3 overNear = max(max(-gcNear, gcNear - float3(int3(wp.gridDimsAndTotal.xyz) - 1)), float3(0.0));
        float nearGeo = saturate(1.0 - max(max(overNear.x, max(overNear.y, overNear.z)) - 0.5, 0.0) / 1.5);
        firstCascade = (nearGeo > 0.001) ? 0u : 1u;
        lastCascade = (nearGeo < 0.999) ? 1u : 0u;
    }
    float4 worldRefl = float4(0.0);
    float occ = 0.0;
    [loop]
    for (uint c = firstCascade; c <= lastCascade; ++c) {
        WorldProbeParams cp = (c == 0u) ? wp : probeParamsBuf[1];
        uint slotOff = (c == 0u) ? 0u : wp.gridDimsAndTotal.w;
        float cOcc = 0.0;
        float4 cRefl = evaluateWorldProbeReflectionCascade(probeSlots, cp, slotOff, worldPos, surfaceN, reflDir,
                                                           viewDir, c != 0u, cOcc);
        if (c == 0u) {
            worldRefl = cRefl;
            occ = cOcc;
        } else {
            float nearA = worldRefl.a;
            float farW = (1.0 - nearA) * cRefl.a;
            float combW = nearA + farW;
            if (combW > 1e-6) {
                worldRefl = float4((worldRefl.rgb * nearA + cRefl.rgb * farW) / combW, saturate(combW));
                occ = (occ * nearA + cOcc * farW) / combW;
            }
        }
    }
    bool forceLocal = (wp.surfaceCacheInfo.y == 0u) || (wp.biasAndTemporal.w >= 0.0);
    outLocalOcc = saturate(worldRefl.a * (forceLocal ? 1.0 : occ));
    if (outLocalOcc < 0.999 && (wp.surfaceCacheInfo.w & kWorldProbeFlagHasFarField) != 0u) {
        float ffSkyEsc = 1.0;
        float3 ffRad = evaluateFarFieldRayEscape(probeParamsBuf, probeSlots, worldPos, reflDir, float3(0.0), ffSkyEsc);
        float ffOcc = saturate(1.0 - ffSkyEsc);
        if (ffOcc > 0.01) {
            float rem = (1.0 - outLocalOcc) * ffOcc;
            float comb = outLocalOcc + rem;
            if (comb > 1e-5) {
                worldRefl.rgb = (worldRefl.rgb * outLocalOcc + ffRad * rem) / comb;
                outLocalOcc = saturate(comb);
            }
        }
    }
    return worldRefl;
}

// Spec 0336 / ADR 0370 D1: Zero-loop 1-probe back-face transmission lookup for thin double-sided foliage.
// Loads probe grid bounds only inside the cold foliage branch so caller keeps zero extra live VGPRs across GI peak.
float4 evaluateWorldProbeBackfaceFast(StructuredBuffer<WorldProbeParams> probeParamsBuf,
                                      StructuredBuffer<WorldProbeSlot> probeSlots,
                                      float3 worldPos, float3 backDir) {
    float4 os = probeParamsBuf[0].gridOriginAndSpacing;
    uint4 dt = probeParamsBuf[0].gridDimsAndTotal;
    float spacing = max(os.w, 1e-4);
    float3 gc = (worldPos + backDir * (spacing * 0.5) - os.xyz) / spacing;
    int3 dims = int3(dt.xyz);
    uint slotOff = 0u;
    if ((probeParamsBuf[0].surfaceCacheInfo.w & 4u) != 0u) {
        float3 overN = max(max(-gc, gc - float3(dims - 1)), float3(0.0));
        if (max(overN.x, max(overN.y, overN.z)) > 0.5) {
            float4 farOS = probeParamsBuf[1].gridOriginAndSpacing;
            float farSpacing = max(farOS.w, 1e-4);
            gc = (worldPos + backDir * (farSpacing * 0.5) - farOS.xyz) / farSpacing;
            dims = int3(probeParamsBuf[1].gridDimsAndTotal.xyz);
            slotOff = dt.w;
        }
    }
    if (dims.x <= 1 || dims.y <= 1 || dims.z <= 1) return float4(0.0);
    float3 over = max(max(-gc, gc - float3(dims - 1)), float3(0.0));
    float domainFade = saturate(1.0 - max(max(over.x, max(over.y, over.z)) - 0.5, 0.0) / 1.5);
    if (domainFade <= 0.0) return float4(0.0);

    int3 cell = clamp(int3(floor(gc + 0.5)), int3(0), dims - 1);
    uint slotIdx = slotOff + uint(cell.x + dims.x * (cell.y + dims.y * cell.z));
    if ((asuint(probeSlots[slotIdx].posAndFlags.w) & 3u) != 3u) {
        cell = clamp(int3(floor(gc + backDir + 0.5)), int3(0), dims - 1);
        slotIdx = slotOff + uint(cell.x + dims.x * (cell.y + dims.y * cell.z));
        if ((asuint(probeSlots[slotIdx].posAndFlags.w) & 3u) != 3u) return float4(0.0);
    }
    int2 oc = clamp(int2(floor(octEncode(backDir) * 6.0)), int2(0), int2(5));
    float4 irr = unpackHalf4(probeSlots[slotIdx].irradiance[uint(oc.y * 6 + oc.x)]);
    return float4(max(irr.rgb, float3(0.0)), saturate(irr.a * domainFade));
}

// Spec 0336 / ADR 0370 D2: Zero-bias volumetric WorldProbe GI query for translucent VFX puffs/ribbons.
float4 evaluateWorldProbeVolumetricCascade(StructuredBuffer<WorldProbeSlot> probeSlots, WorldProbeParams params,
                                           uint slotOffset, float3 worldPos, float3 sampleDir, float backWeight,
                                           bool fastFar) {
    float spacing = max(params.gridOriginAndSpacing.w, 1e-4);
    float3 gridOrigin = params.gridOriginAndSpacing.xyz;
    int3 dims = int3(params.gridDimsAndTotal.xyz);
    if (dims.x <= 1 || dims.y <= 1 || dims.z <= 1) return float4(0.0);

    float3 gridCoord = (worldPos - gridOrigin) / spacing;
    float3 maxGrid = float3(dims - 1);
    float3 over = max(max(-gridCoord, gridCoord - maxGrid), float3(0.0));
    float domainFade = saturate(1.0 - max(max(over.x, max(over.y, over.z)) - 0.5, 0.0) / 1.5);
    if (domainFade <= 0.0) return float4(0.0);

    float3 clampedCoord = clamp(gridCoord, float3(0.0), maxGrid - 1e-4);
    int3 baseCell = int3(floor(clampedCoord));
    float3 alpha = clampedCoord - float3(baseCell);
    float dMax = max(params.probeTuning.x, 1e-3);
    float gamma = max(params.probeTuning.z, 0.5);
    float varianceFloor = max(params.probeTuning.w, 1e-5);

    float3 sumIrr = float3(0.0);
    float sumWeight = 0.0;
    float sumValid = 0.0;
    for (int i = 0; i < 8; ++i) {
        int3 off = int3(i & 1, (i >> 1) & 1, (i >> 2) & 1);
        float3 tr3 = lerp(1.0 - alpha, alpha, float3(off));
        float trilin = tr3.x * tr3.y * tr3.z;
        if (trilin <= 1e-6) continue;
        int3 cell = clamp(baseCell + off, int3(0), dims - 1);
        uint slotIdx = slotOffset + uint(cell.x + dims.x * (cell.y + dims.y * cell.z));
        float4 posAndFlags = probeSlots[slotIdx].posAndFlags;
        if ((asuint(posAndFlags.w) & 3u) != 3u) continue;

        float3 toPoint = worldPos - posAndFlags.xyz;
        float dist = length(toPoint);
        float vis = 1.0;
        if (dist > 1e-5) {
            float3 probeToPoint = toPoint / dist;
            float r = saturate(dist / dMax);
            float2 mom = fastFar ? sampleProbeMomentsNearest(probeSlots, slotIdx, probeToPoint)
                                 : sampleProbeMoments(probeSlots, slotIdx, probeToPoint);
            if (r > mom.x) {
                float variance = max(mom.y - mom.x * mom.x, varianceFloor);
                float diff = r - mom.x;
                vis = variance / (variance + diff * diff);
            }
        }
        float baseW = trilin * pow(saturate(vis), gamma);
        float4 irrF = sampleProbeIrradiance(probeSlots, slotIdx, sampleDir);
        float4 irrB = sampleProbeIrradiance(probeSlots, slotIdx, -sampleDir);
        float4 irr = lerp(irrF, irrB, backWeight);
        float w = baseW * saturate(irr.a);
        sumIrr += irr.rgb * w;
        sumWeight += w;
        sumValid += trilin * saturate(irr.a);
    }
    if (sumWeight <= 1e-6) return float4(0.0);
    return float4(max(sumIrr / sumWeight, float3(0.0)), saturate(sumValid * domainFade));
}

float4 evaluateWorldProbeVolumetricDualCascade(StructuredBuffer<WorldProbeParams> probeParamsBuf,
                                               StructuredBuffer<WorldProbeSlot> probeSlots,
                                               float3 worldPos, float3 sampleDir, float backWeight) {
    WorldProbeParams wp = probeParamsBuf[0];
    bool hasFar = (wp.surfaceCacheInfo.w & 4u) != 0u;
    uint firstCascade = 0u;
    uint lastCascade = 0u;
    if (hasFar) {
        float3 gcNear = (worldPos - wp.gridOriginAndSpacing.xyz) / max(wp.gridOriginAndSpacing.w, 1e-4);
        float3 overNear = max(max(-gcNear, gcNear - float3(int3(wp.gridDimsAndTotal.xyz) - 1)), float3(0.0));
        float nearGeo = saturate(1.0 - max(max(overNear.x, max(overNear.y, overNear.z)) - 0.5, 0.0) / 1.5);
        firstCascade = (nearGeo > 0.001) ? 0u : 1u;
        lastCascade = (nearGeo < 0.999) ? 1u : 0u;
    }
    float4 worldIrr = float4(0.0);
    [loop]
    for (uint c = firstCascade; c <= lastCascade; ++c) {
        WorldProbeParams cp = (c == 0u) ? wp : probeParamsBuf[1];
        uint slotOff = (c == 0u) ? 0u : wp.gridDimsAndTotal.w;
        float4 cIrr = evaluateWorldProbeVolumetricCascade(probeSlots, cp, slotOff, worldPos, sampleDir, backWeight,
                                                          c != 0u);
        if (c == 0u) {
            worldIrr = cIrr;
        } else {
            float farW = (1.0 - worldIrr.a) * cIrr.a;
            float combW = worldIrr.a + farW;
            if (combW > 1e-6) {
                worldIrr = float4((worldIrr.rgb * worldIrr.a + cIrr.rgb * farW) / combW, saturate(combW));
            }
        }
    }
    return worldIrr;
}

// Spec 0336 / ADR 0370 D2: Modulate height-fog in-scattering color from an already-evaluated GI irradiance sample.
float3 modulateFogColorWithWorldProbe(float3 baseFogColor, float4 volGi, float3 skyAmb) {
    if (volGi.a <= 1e-4) return baseFogColor;
    float3 giRad = volGi.rgb / kRomaPi;
    float skyLum = dot(skyAmb, float3(0.2126, 0.7152, 0.0722));
    float skyWeight = saturate(skyLum / 0.15);
    float3 skyRef = max(skyAmb, float3(skyLum * 0.25) + 1e-4);
    float3 modFactor = lerp(min(giRad, float3(4.0)), clamp(giRad / skyRef, float3(0.0), float3(3.0)), skyWeight);
    return lerp(baseFogColor, baseFogColor * modFactor, saturate(volGi.a));
}

// Spec 0336 / ADR 0370 D2: Dual-cascade WorldProbe height-fog in-scattering color (used by VFX shaders).
float3 evaluateWorldProbeFogColor(StructuredBuffer<WorldProbeParams> probeParamsBuf,
                                  StructuredBuffer<WorldProbeSlot> probeSlots,
                                  float3 cameraWorldPos, float3 worldPos, float3 baseFogColor, float3 skyAmb) {
    float3 fogPos = lerp(cameraWorldPos, worldPos, 0.65);
    static const float3 kFogDiagDir = float3(0.57735027, 0.57735027, 0.57735027);
    float4 volGi = evaluateWorldProbeVolumetricDualCascade(probeParamsBuf, probeSlots, fogPos, kFogDiagDir, 0.5);
    return modulateFogColorWithWorldProbe(baseFogColor, volGi, skyAmb);
}

// Spec 0287 / ADR 0324 D1: Acyclic 1-frame-lagged Near->Far probe continuation at analytical Near AABB exit.
float3 evaluateNearToFarContinuation(StructuredBuffer<WorldProbeSlot> prevSlots, WorldProbeParams farParams,
                                     uint farSlotOffset, float3 rayOrigin, float3 dir,
                                     float3 nearCenter, float3 nearHalfExtents, float3 skyRad) {
    int3 dims = int3(farParams.gridDimsAndTotal.xyz);
    if (dims.x <= 1 || dims.y <= 1 || dims.z <= 1) return skyRad;

    float3 safeDir = float3(
        abs(dir.x) > 1e-6 ? dir.x : (dir.x >= 0.0 ? 1e-6 : -1e-6),
        abs(dir.y) > 1e-6 ? dir.y : (dir.y >= 0.0 ? 1e-6 : -1e-6),
        abs(dir.z) > 1e-6 ? dir.z : (dir.z >= 0.0 ? 1e-6 : -1e-6));
    float3 invDir = 1.0 / safeDir;
    float3 t0 = (nearCenter - nearHalfExtents - rayOrigin) * invDir;
    float3 t1 = (nearCenter + nearHalfExtents - rayOrigin) * invDir;
    float3 tMax3 = max(t0, t1);
    float tExit = min(tMax3.x, min(tMax3.y, tMax3.z));
    float3 exitPos = rayOrigin + dir * max(tExit - 0.1, 0.0);

    float spacing = max(farParams.gridOriginAndSpacing.w, 1e-4);
    float3 gridCoord = (exitPos - farParams.gridOriginAndSpacing.xyz) / spacing;
    float3 maxGrid = float3(dims - 1);
    float3 over = max(max(-gridCoord, gridCoord - maxGrid), float3(0.0));
    float domainFade = saturate(1.0 - max(max(over.x, max(over.y, over.z)) - 0.5, 0.0) / 1.5);
    if (domainFade <= 0.0) return skyRad;

    float3 clampedCoord = clamp(gridCoord, float3(0.0), maxGrid - 1e-4);
    int3 baseCell = int3(floor(clampedCoord));
    float3 alpha = clampedCoord - float3(baseCell);

    float dMax = max(farParams.probeTuning.x, 1e-3);
    float gamma = max(farParams.probeTuning.z, 0.5);
    float varianceFloor = max(farParams.probeTuning.w, 1e-5);

    int2 ic = clamp(int2(floor(octEncode(dir) * 6.0)), int2(0), int2(5));
    uint iIdx = uint(ic.y * 6 + ic.x);

    float3 sumIrr = float3(0.0);
    float sumWeight = 0.0;
    float sumValidWeight = 0.0;

    [loop]
    for (int i = 0; i < 8; ++i) {
        int3 off = int3(i & 1, (i >> 1) & 1, (i >> 2) & 1);
        float3 trilin3 = lerp(1.0 - alpha, alpha, float3(off));
        float trilin = trilin3.x * trilin3.y * trilin3.z;
        if (trilin <= 1e-6) continue;

        int3 cell = clamp(baseCell + off, int3(0), dims - 1);
        uint slotIdx = farSlotOffset + uint(cell.x + dims.x * (cell.y + dims.y * cell.z));
        float4 posAndFlags = prevSlots[slotIdx].posAndFlags;
        if ((asuint(posAndFlags.w) & 3u) != 3u) continue;

        float3 toPoint = exitPos - posAndFlags.xyz;
        float dist = length(toPoint);
        float3 probeToPoint = dist > 1e-5 ? (toPoint / dist) : dir;
        float sideW = 0.5 + 0.5 * saturate(dot(dir, probeToPoint) * 0.5 + 0.5);

        float r = saturate(dist / dMax);
        float2 mom = sampleProbeMomentsNearest(prevSlots, slotIdx, probeToPoint);
        float vis = 1.0;
        if (r > mom.x) {
            float variance = max(mom.y - mom.x * mom.x, varianceFloor);
            float diff = r - mom.x;
            vis = variance / (variance + diff * diff);
        }
        float v = saturate(vis);
        float baseW = trilin * sideW * (v * v);
        if (baseW <= 1e-3) {
            sumValidWeight += trilin;
            continue;
        }

        float4 irrAndConf = unpackHalf4(prevSlots[slotIdx].irradiance[iIdx]);
        float w = baseW * saturate(irrAndConf.a);
        sumIrr += irrAndConf.rgb * w;
        sumWeight += w;
        sumValidWeight += trilin * saturate(irrAndConf.a);
    }

    if (sumWeight <= 1e-6) return skyRad;
    float3 farRad = max(sumIrr / sumWeight, float3(0.0)) / kRomaPi;
    return lerp(skyRad, farRad, saturate(sumValidWeight * domainFade));
}

// Single-tap nearest Far probe continuation for selective cosine BOM-DDA supplement (avoids duplicate 8-tap loop inlining).
float3 evaluateNearToFarContinuationFast(StructuredBuffer<WorldProbeSlot> prevSlots, WorldProbeParams farParams,
                                         uint farSlotOffset, float3 rayOrigin, float3 dir,
                                         float3 nearCenter, float3 nearHalfExtents, float3 skyRad) {
    int3 dims = int3(farParams.gridDimsAndTotal.xyz);
    if (dims.x <= 1 || dims.y <= 1 || dims.z <= 1) return skyRad;

    float3 safeDir = float3(
        abs(dir.x) > 1e-6 ? dir.x : (dir.x >= 0.0 ? 1e-6 : -1e-6),
        abs(dir.y) > 1e-6 ? dir.y : (dir.y >= 0.0 ? 1e-6 : -1e-6),
        abs(dir.z) > 1e-6 ? dir.z : (dir.z >= 0.0 ? 1e-6 : -1e-6));
    float3 invDir = 1.0 / safeDir;
    float3 tMax3 = max((nearCenter - nearHalfExtents - rayOrigin) * invDir,
                       (nearCenter + nearHalfExtents - rayOrigin) * invDir);
    float tExit = min(tMax3.x, min(tMax3.y, tMax3.z));
    float3 exitPos = rayOrigin + dir * max(tExit - 0.5, 0.0);

    float spacing = max(farParams.gridOriginAndSpacing.w, 1e-4);
    float3 gridCoord = (exitPos - farParams.gridOriginAndSpacing.xyz) / spacing;
    float3 maxGrid = float3(dims - 1);
    float3 over = max(max(-gridCoord, gridCoord - maxGrid), float3(0.0));
    float domainFade = saturate(1.0 - max(max(over.x, max(over.y, over.z)) - 0.5, 0.0) / 1.5);
    if (domainFade <= 0.0) return skyRad;

    int3 cell = clamp(int3(round(gridCoord)), int3(0), dims - 1);
    uint slotIdx = farSlotOffset + uint(cell.x + dims.x * (cell.y + dims.y * cell.z));
    if ((asuint(prevSlots[slotIdx].posAndFlags.w) & 3u) != 3u) {
        // Fallback 1 step toward rayOrigin if the boundary Far probe sits inside solid geometry.
        float3 altCoord = (rayOrigin - farParams.gridOriginAndSpacing.xyz) / spacing;
        int3 altCell = clamp(int3(round(altCoord)), int3(0), dims - 1);
        slotIdx = farSlotOffset + uint(altCell.x + dims.x * (altCell.y + dims.y * altCell.z));
        if ((asuint(prevSlots[slotIdx].posAndFlags.w) & 3u) != 3u) return skyRad;
    }

    int2 ic = clamp(int2(floor(octEncode(dir) * 6.0)), int2(0), int2(5));
    float4 irrAndConf = unpackHalf4(prevSlots[slotIdx].irradiance[uint(ic.y * 6 + ic.x)]);
    float conf = saturate(irrAndConf.a * domainFade);
    if (conf <= 1e-4) return skyRad;
    return lerp(skyRad, max(irrAndConf.rgb, float3(0.0)) / kRomaPi, conf);
}

float4 evaluateScreenProbeIrradiance(StructuredBuffer<ScreenProbeAnchor> screenAnchors, ScreenProbeParams sp,
                                     int2 pixel, float3 worldPos, float3 worldN, float depth) {
    int2 tiles = int2(sp.screenAndTiles.zw);
    if (tiles.x <= 0 || tiles.y <= 0) return float4(0.0);

    // Spec 0278 / ADR 0315 D1: zero-at-boundary 2x2 bilinear tent; low support smoothly falls back to WorldProbe via Cs.
    float2 tileF = (float2(pixel) + 0.5) * (1.0 / 16.0) - 0.5;
    int2 baseTile = int2(floor(tileF));
    float2 frac = saturate(tileF - float2(baseTile));
    float planeTol = max(sp.temporalAndFilter.y, 0.005 * depth);
    float normalCosMin = sp.temporalAndFilter.z;

    float3 sumIrr = float3(0.0);
    float sumW = 0.0;
    float sumSupport = 0.0;

    for (int dy = 0; dy <= 1; ++dy) {
        int ty = baseTile.y + dy;
        if (ty < 0 || ty >= tiles.y) continue;
        float by = (dy == 0) ? (1.0 - frac.y) : frac.y;
        for (int dx = 0; dx <= 1; ++dx) {
            int tx = baseTile.x + dx;
            if (tx < 0 || tx >= tiles.x) continue;
            float bw = ((dx == 0) ? (1.0 - frac.x) : frac.x) * by;
            if (bw <= 0.0) continue;
            uint idx = uint(ty) * sp.screenAndTiles.z + uint(tx);
            uint2 normSurf = screenAnchors[idx].normalAndSurface;
            if ((normSurf.y & 0x10000u) == 0u) continue;
            float4 posDepth = screenAnchors[idx].worldPosAndDepth;
            if (posDepth.w <= 0.0) continue;
            float3 aN = unpackOctNormal16(normSurf.x);
            float nDot = dot(aN, worldN);
            if (nDot <= normalCosMin) continue;
            float planeOff = abs(dot(posDepth.xyz - worldPos, worldN));
            if (planeOff >= planeTol) continue;
            float zRel = abs(posDepth.w - depth) / max(depth, 0.1);
            if (zRel >= 0.12) continue;

            float planeW = saturate(1.0 - planeOff / planeTol);
            float normW = saturate((nDot - normalCosMin) / max(1.0 - normalCosMin, 1e-3));
            float depthW = saturate((0.12 - zRel) * 40.0);
            float4 irrC = unpackHalf4(screenAnchors[idx].irradianceAndConf);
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

// Spec 0352 / ADR 0386: Packed Dual-Layer Far-Field Sky Visibility & Long-Range Terrain/Foliage Macro-Bounce GI.
struct FarFieldSkyGiHeader {
    float4 boundsMinAndInvSpanXZ;   // {minX, minZ, 1/spanX, 1/spanZ}
    uint4 gridDimsAndSlot;          // {dimX, dimZ, farFieldSlotOffset, flags: bit0=active, bit1=hasSun, bit2=blackSky}
    float4 heightRangeAndCellSize;  // {minY, maxY, cellSizeX, cellSizeZ}
    float4 sunDirAndIntensity;      // {toSun.x, toSun.y, toSun.z, sunIntensity}
    float4 sunColorAndBounceScale;  // {sunR, sunG, sunB, bounceScale}
    float4 skyIrrAndOccStrength;    // {skyIrrR, skyIrrG, skyIrrB, skyOccStrength}
};

struct FarFieldSkyGiSample {
    float skyVis;      // Occluded diffuse sky IBL multiplier in [0, 1]
    float specSkyVis;  // Occluded specular sky IBL multiplier in [0, 1]
    float3 bounceIrr;  // Sun/sky-lit macro terrain/wall/foliage bounce irradiance
    float weight;      // Domain & cell coverage weight in [0, 1]
};

FarFieldSkyGiHeader loadFarFieldHeader(StructuredBuffer<WorldProbeParams> probeParamsBuf) {
    WorldProbeParams raw = probeParamsBuf[8];
    FarFieldSkyGiHeader h;
    h.boundsMinAndInvSpanXZ = raw.gridOriginAndSpacing;
    h.gridDimsAndSlot = raw.gridDimsAndTotal;
    h.heightRangeAndCellSize = raw.volumeCenterAndHalf;
    h.sunDirAndIntensity = asfloat(raw.romaInfo);
    h.sunColorAndBounceScale = raw.emitterCenterAndHalfU;
    h.skyIrrAndOccStrength = raw.emitterUAndHalfV;
    return h;
}

uint4 loadFarFieldCell(StructuredBuffer<WorldProbeSlot> probeSlots, uint slotBase, uint cellIdx) {
    uint s = slotBase + (cellIdx >> 5u);
    uint local = cellIdx & 31u;
    if (local < 16u) {
        uint2 a = probeSlots[s].irradiance[local * 2u];
        uint2 b = probeSlots[s].irradiance[local * 2u + 1u];
        return uint4(a.x, a.y, b.x, b.y);
    }
    uint m = (local - 16u) * 4u;
    return uint4(probeSlots[s].distanceMoments[m + 0u], probeSlots[s].distanceMoments[m + 1u],
                 probeSlots[s].distanceMoments[m + 2u], probeSlots[s].distanceMoments[m + 3u]);
}

float sampleFarFieldHorizonAzimuth(uint horizonNibbles, float2 dirXZ) {
    float angle = atan2(dirXZ.y, dirXZ.x);
    float f = frac(angle * (1.0 / (2.0 * kRomaPi))) * 8.0;
    uint k0 = uint(floor(f)) & 7u;
    uint k1 = (k0 + 1u) & 7u;
    float t = frac(f);
    float h0 = float((horizonNibbles >> (k0 * 4u)) & 15u) * (1.0 / 15.0);
    float h1 = float((horizonNibbles >> (k1 * 4u)) & 15u) * (1.0 / 15.0);
    return lerp(h0, h1, t);
}

FarFieldSkyGiSample evaluateFarFieldSkyGi(StructuredBuffer<WorldProbeParams> probeParamsBuf,
                                          StructuredBuffer<WorldProbeSlot> probeSlots,
                                          float3 worldPos, float3 worldN, bool isFoliage) {
    FarFieldSkyGiSample outS;
    outS.skyVis = 1.0;
    outS.specSkyVis = 1.0;
    outS.bounceIrr = float3(0.0);
    outS.weight = 0.0;
    if ((probeParamsBuf[0].surfaceCacheInfo.w & kWorldProbeFlagHasFarField) == 0u) return outS;

    FarFieldSkyGiHeader hdr = loadFarFieldHeader(probeParamsBuf);
    uint dimX = hdr.gridDimsAndSlot.x;
    uint dimZ = hdr.gridDimsAndSlot.y;
    if ((hdr.gridDimsAndSlot.w & 1u) == 0u || dimX < 4u || dimZ < 4u) return outS;

    float2 uv = (worldPos.xz - hdr.boundsMinAndInvSpanXZ.xy) * hdr.boundsMinAndInvSpanXZ.zw;
    float2 edgeDist = min(uv, 1.0 - uv);
    float domainFade = smoothstep(0.0, 0.04, min(edgeDist.x, edgeDist.y));
    if (domainFade <= 1e-4) return outS;

    float2 gc = uv * float2(float(dimX), float(dimZ)) - 0.5;
    int2 baseC = int2(floor(gc));
    float2 fracC = saturate(gc - float2(baseC));
    uint slotBase = hdr.gridDimsAndSlot.z;

    float sumSkyVis = 0.0;
    float sumSkyOpen = 0.0;
    float sumUnder = 0.0;
    float sumCanopy = 0.0;
    float3 sumAlbedo = float3(0.0);
    float sumW = 0.0;

    float horizLen2 = dot(worldN.xz, worldN.xz);
    float vertWallFactor = 1.0 - saturate(worldN.y);
    float maxWorldY = hdr.heightRangeAndCellSize.y;

    for (int dz = 0; dz <= 1; ++dz) {
        int cz = clamp(baseC.y + dz, 0, int(dimZ) - 1);
        float wz = (dz == 0) ? (1.0 - fracC.y) : fracC.y;
        for (int dx = 0; dx <= 1; ++dx) {
            int cx = clamp(baseC.x + dx, 0, int(dimX) - 1);
            float bw = ((dx == 0) ? (1.0 - fracC.x) : fracC.x) * wz;
            if (bw <= 1e-5) continue;
            uint4 cell = loadFarFieldCell(probeSlots, slotBase, uint(cz) * dimX + uint(cx));
            if ((cell.y & (1u << 24u)) == 0u) continue;

            float2 heights = unpackHalf2(cell.x);
            float groundY = heights.x;
            float roofTopY = heights.y;
            float skyOpen = float(cell.y & 255u) * (1.0 / 255.0);
            float skyUnder = float((cell.y >> 8u) & 255u) * (1.0 / 255.0);
            float roofCov = float((cell.y >> 16u) & 255u) * (1.0 / 255.0);
            float canopyDens = float((cell.y >> 25u) & 127u) * (1.0 / 127.0);
            float3 albedo = unpackRgb8(cell.z);

            float clearance = max(roofTopY - groundY, 0.0);
            float underT = 0.0;
            if (roofCov > 0.05 && clearance > 1.2) {
                float roofMargin = max(min(clearance * 0.45, 2.0), 0.6);
                underT = smoothstep(roofTopY - 0.25, roofTopY - roofMargin, worldPos.y);
            }
            float cellVis = lerp(skyOpen, skyUnder, underT);
            if (underT < 0.5 && worldPos.y > groundY + 1.0) {
                float elevRelax = saturate((worldPos.y - groundY - 1.0) / max(maxWorldY - groundY, 4.0));
                cellVis = lerp(cellVis, 1.0, elevRelax * 0.65 * (1.0 - underT));
            }
            if (horizLen2 > 1e-4) {
                float hSin = sampleFarFieldHorizonAzimuth(cell.w, worldN.xz);
                float dirVis = saturate(1.0 - hSin * vertWallFactor * 0.72);
                cellVis *= dirVis;
            }

            sumSkyVis += cellVis * bw;
            sumSkyOpen += skyOpen * bw;
            sumUnder += underT * bw;
            sumCanopy += canopyDens * bw;
            sumAlbedo += albedo * bw;
            sumW += bw;
        }
    }

    if (sumW <= 1e-4) return outS;
    float invW = 1.0 / sumW;
    float avgSkyVis = saturate(sumSkyVis * invW);
    float avgSkyOpen = saturate(sumSkyOpen * invW);
    float avgUnder = saturate(sumUnder * invW);
    float avgCanopy = saturate(sumCanopy * invW);
    float3 avgAlbedo = sumAlbedo * invW;

    float occStrength = saturate(hdr.skyIrrAndOccStrength.w);
    float skyVis = lerp(1.0, avgSkyVis, occStrength);
    if (isFoliage) {
        skyVis *= (1.0 - 0.25 * avgCanopy * avgUnder);
    }
    float specSkyVis = lerp(1.0, saturate(avgSkyVis * (1.0 - 0.35 * avgUnder)), occStrength);

    bool hasSun = (hdr.gridDimsAndSlot.w & 2u) != 0u;
    float3 toSun = hdr.sunDirAndIntensity.xyz;
    float sunFactor = hasSun ? (hdr.sunDirAndIntensity.w * saturate(toSun.y) * max(avgSkyOpen, 0.15)) : 0.0;
    float3 sunMacroIrr = hdr.sunColorAndBounceScale.rgb * sunFactor;
    float3 skyMacroIrr = hdr.skyIrrAndOccStrength.rgb * avgSkyOpen;
    float bounceScale = hdr.sunColorAndBounceScale.w;
    float3 bounceIrr = avgAlbedo * (sunMacroIrr + skyMacroIrr) * (bounceScale * saturate(1.0 - 0.65 * skyVis));

    if (isFoliage) {
        float backSun = hasSun ? (0.35 + 0.65 * saturate(dot(-worldN, toSun))) : 0.35;
        float3 foliageTint = lerp(avgAlbedo, float3(0.24, 0.34, 0.12), 0.25);
        bounceIrr += foliageTint * (sunMacroIrr * 0.35 * backSun + skyMacroIrr * 0.15) * (0.45 + 0.55 * avgCanopy);
    }

    outS.skyVis = saturate(skyVis);
    outS.specSkyVis = saturate(specSkyVis);
    outS.bounceIrr = max(bounceIrr, float3(0.0));
    outS.weight = saturate(domainFade * sumW);
    return outS;
}

float3 evaluateFarFieldRayEscape(StructuredBuffer<WorldProbeParams> probeParamsBuf,
                                 StructuredBuffer<WorldProbeSlot> probeSlots,
                                 float3 rayOrigin, float3 dir, float3 skyRad, out float outEscapedSky) {
    outEscapedSky = 1.0;
    if ((probeParamsBuf[0].surfaceCacheInfo.w & kWorldProbeFlagHasFarField) == 0u) return skyRad;

    FarFieldSkyGiHeader hdr = loadFarFieldHeader(probeParamsBuf);
    uint dimX = hdr.gridDimsAndSlot.x;
    uint dimZ = hdr.gridDimsAndSlot.y;
    if ((hdr.gridDimsAndSlot.w & 1u) == 0u || dimX < 4u || dimZ < 4u) return skyRad;

    float2 uv = (rayOrigin.xz - hdr.boundsMinAndInvSpanXZ.xy) * hdr.boundsMinAndInvSpanXZ.zw;
    float2 edgeDist = min(uv, 1.0 - uv);
    float domainFade = smoothstep(0.0, 0.04, min(edgeDist.x, edgeDist.y));
    if (domainFade <= 1e-4) return skyRad;

    // 2x2 bilinear interpolation matches evaluateFarFieldSkyGi and avoids blocky nearest-cell reflection tiles.
    float2 gc = uv * float2(float(dimX), float(dimZ)) - 0.5;
    int2 baseC = int2(floor(gc));
    float2 fracC = saturate(gc - float2(baseC));
    uint slotBase = hdr.gridDimsAndSlot.z;
    bool hasHorizDir = dot(dir.xz, dir.xz) > 1e-4;

    float sumOcc = 0.0;
    float sumSkyOpen = 0.0;
    float3 sumAlbedo = float3(0.0);
    float sumW = 0.0;

    for (int dz = 0; dz <= 1; ++dz) {
        int cz = clamp(baseC.y + dz, 0, int(dimZ) - 1);
        float wz = (dz == 0) ? (1.0 - fracC.y) : fracC.y;
        for (int dx = 0; dx <= 1; ++dx) {
            int cx = clamp(baseC.x + dx, 0, int(dimX) - 1);
            float bw = ((dx == 0) ? (1.0 - fracC.x) : fracC.x) * wz;
            if (bw <= 1e-5) continue;
            uint4 cell = loadFarFieldCell(probeSlots, slotBase, uint(cz) * dimX + uint(cx));
            if ((cell.y & (1u << 24u)) == 0u) continue;

            float2 heights = unpackHalf2(cell.x);
            float groundY = heights.x;
            float roofTopY = heights.y;
            float skyOpen = float(cell.y & 255u) * (1.0 / 255.0);
            float roofCov = float((cell.y >> 16u) & 255u) * (1.0 / 255.0);
            float3 cellAlbedo = unpackRgb8(cell.z);

            float cellOcc = 0.0;
            if (roofCov > 0.20 && (roofTopY - groundY) > 1.2 && rayOrigin.y < roofTopY - 0.30 && dir.y > 0.05) {
                cellOcc = roofCov;
            }
            if (hasHorizDir) {
                float hSin = sampleFarFieldHorizonAzimuth(cell.w, dir.xz);
                float elevAtten = 1.0 - saturate((rayOrigin.y - groundY - 0.5) / 24.0) * 0.5;
                float effSin = saturate(hSin * elevAtten);
                if (effSin > 0.02) {
                    cellOcc = max(cellOcc, smoothstep(effSin + 0.08, effSin - 0.08, dir.y));
                }
            }
            if (dir.y < -0.05 && rayOrigin.y >= groundY - 0.5) {
                cellOcc = max(cellOcc, smoothstep(-0.05, -0.25, dir.y));
            }

            sumOcc += cellOcc * bw;
            sumSkyOpen += skyOpen * bw;
            sumAlbedo += cellAlbedo * bw;
            sumW += bw;
        }
    }
    if (sumW <= 1e-4) return skyRad;
    float invW = 1.0 / sumW;
    float occ = saturate((sumOcc * invW) * saturate(hdr.skyIrrAndOccStrength.w) * domainFade);
    if (occ <= 0.01) return skyRad;

    float skyOpen = saturate(sumSkyOpen * invW);
    float3 albedo = sumAlbedo * invW;
    bool hasSun = (hdr.gridDimsAndSlot.w & 2u) != 0u;
    float sunFactor = hasSun ? (hdr.sunDirAndIntensity.w * saturate(hdr.sunDirAndIntensity.y) * max(skyOpen, 0.15)) : 0.0;
    float3 sunMacroIrr = hdr.sunColorAndBounceScale.rgb * sunFactor;
    float3 skyMacroIrr = hdr.skyIrrAndOccStrength.rgb * skyOpen;
    float3 macroRad = (albedo / kRomaPi) * (sunMacroIrr + skyMacroIrr) * hdr.sunColorAndBounceScale.w;
    outEscapedSky = 1.0 - occ;
    return lerp(skyRad, max(macroRad, float3(0.0)), occ);
}

#endif

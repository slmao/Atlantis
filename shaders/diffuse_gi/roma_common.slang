// Shared GPU structures and octahedral/FP16 helpers for ROMA + World Probe GI (Spec 0260 / ADR 0297).

static const float kRomaPi = 3.14159265358979323846;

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
    uint flags;                // bit 0: dualZ (1 = ROMA-2Z, 0 = ROMA-1Z)
    float4 halfExtentsAndPad;  // xyz = volumeHalfExtents (<=0 falls back to axis.centerAndHalf.w)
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
    uint4 state;               // x = lastUpdateFrame, y = lightingVersion, z = asuint(validCoverage), w = pad
};

struct WorldProbeParams {
    float4 gridOriginAndSpacing;      // xyz = gridOrigin, w = spacing
    uint4 gridDimsAndTotal;           // xyz = (gx, gy, gz), w = totalSlots
    float4 volumeCenterAndHalf;       // xyz = bomCenter, w = bomHalfExtent (max half extent)
    uint4 romaInfo;                   // x = resolution, y = wordsPerColumn, z = surfaceRectCount, w = surfaceAtlasRes
    float4 emitterCenterAndHalfU;     // xyz = lightCenter, w = halfU
    float4 emitterUAndHalfV;          // xyz = lightU, w = halfV
    float4 emitterVAndScale;          // xyz = lightV, w = lightIntensityScale
    float4 probeTuning;               // x = dMax, y = momentExponent, z = chebyshevGamma, w = varianceFloor
    float4 biasAndTemporal;           // x = normalBias, y = viewBias, z = temporalBlend, w = constantOverride (<0 off)
    uint4 frameState;                 // x = frameIndex, y = lightingVersion, z = updateStride, w = updatePhase
    float4 volumeHalfExtentsAndBeta;  // xyz = volumeHalfExtents, w = multiBounceBeta (0 = single-bounce)
    uint4 surfaceCacheInfo;           // x = surfaceRecordCount, y = hasSkyEnv, z = traceMode (0=ROMA,1=DDA),
                                      // w = flags: bit0=screenProbe, bit1=carryOverRefresh, bits[8..31]=int8x3 scrollShift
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

// Spec 0265 / ADR 0302 D2: 16-byte static occupied-voxel record paired with 4-byte RGB9E5 lit exitant radiance.
struct SurfaceVoxelStatic {
    uint octNormal;         // packOctNormal16(geometricNormal)
    uint albedoAndFlags;    // R8 | (G8<<8) | (B8<<16) | (flags<<24): bit0=doubleSided, bit1=conflict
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

// Core Vulkan 1.0 branchless FP16 pack/unpack using pure 32-bit uint ops (OpCapability Shader only).
uint floatToHalfBits(float value) {
    float clamped = clamp(value, -65504.0, 65504.0);
    uint bits = asuint(clamped);
    uint sign = (bits >> 16u) & 0x8000u;
    int exp = int((bits >> 23u) & 0xFFu) - 127 + 15;
    uint mant = bits & 0x7FFFFFu;
    uint norm = ((uint(clamp(exp, 1, 30)) << 10u) + ((mant + 0x1000u) >> 13u));
    uint subShift = uint(clamp(14 - exp, 14, 24));
    uint sub = (exp > -10) ? ((mant | 0x800000u) >> subShift) : 0u;
    return sign | ((exp <= 0) ? sub : norm);
}

float halfBitsToFloat(uint h) {
    uint sign = (h & 0x8000u) << 16u;
    uint exp = (h >> 10u) & 0x1Fu;
    uint mant = h & 0x3FFu;
    float norm = asfloat(sign | ((exp + 112u) << 23u) | (mant << 13u));
    float sub = float(mant) * 5.9604644775390625e-8;
    float zeroOrSub = (sign != 0u) ? -sub : sub;
    return (exp == 0u) ? zeroOrSub : norm;
}

uint packHalf2(float2 v) {
    return floatToHalfBits(v.x) | (floatToHalfBits(v.y) << 16u);
}

float2 unpackHalf2(uint bits) {
    return float2(halfBitsToFloat(bits & 0xFFFFu), halfBitsToFloat(bits >> 16u));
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

float4 evaluateWorldProbeIrradiance(StructuredBuffer<WorldProbeSlot> probeSlots, WorldProbeParams params,
                                    float3 worldPos, float3 worldN, float3 viewDir) {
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
        int3 cell = clamp(baseCell + off, int3(0), dims - 1);
        uint slotIdx = uint(cell.x + dims.x * (cell.y + dims.y * cell.z));
        float4 posAndFlags = probeSlots[slotIdx].posAndFlags;
        uint flags = asuint(posAndFlags.w);
        if ((flags & 3u) != 3u) continue;

        float3 trilin3 = lerp(1.0 - alpha, alpha, float3(off));
        float trilin = trilin3.x * trilin3.y * trilin3.z;
        if (trilin <= 1e-6) continue;

        float3 probePos = posAndFlags.xyz;
        float3 toPoint = biasedPos - probePos;
        float dist = length(toPoint);
        float3 probeToPoint = dist > 1e-5 ? (toPoint / dist) : -worldN;

        float3 toProbe = -probeToPoint;
        float normalFacing = pow(saturate(dot(worldN, toProbe) * 0.5 + 0.5), 2.0) + 0.05;

        float r = saturate(dist / dMax);
        float2 mom = sampleProbeMoments(probeSlots, slotIdx, probeToPoint);
        float vis = 1.0;
        if (r > mom.x) {
            float variance = max(mom.y - mom.x * mom.x, varianceFloor);
            float diff = r - mom.x;
            vis = variance / (variance + diff * diff);
        }
        float visW = pow(saturate(vis), gamma);

        float4 v00 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx00]);
        float4 v10 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx10]);
        float4 v01 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx01]);
        float4 v11 = unpackHalf4(probeSlots[slotIdx].irradiance[iIdx11]);
        float4 irrAndConf = lerp(lerp(v00, v10, irrFrac.x), lerp(v01, v11, irrFrac.x), irrFrac.y);
        float w = trilin * normalFacing * visW * saturate(irrAndConf.a);
        sumIrr += irrAndConf.rgb * w;
        sumWeight += w;
        sumValidSlotWeight += trilin * saturate(irrAndConf.a);
    }

    if (sumWeight <= 1e-6) return float4(0.0);
    return float4(max(sumIrr / sumWeight, float3(0.0)), saturate(sumValidSlotWeight * domainFade));
}

float4 evaluateScreenProbeIrradiance(StructuredBuffer<ScreenProbeAnchor> screenAnchors, ScreenProbeParams sp,
                                     int2 pixel, float3 worldPos, float3 worldN, float depth) {
    int2 tiles = int2(sp.screenAndTiles.zw);
    if (tiles.x <= 0 || tiles.y <= 0) return float4(0.0);

    float2 tileF = (float2(pixel) + 0.5) / 16.0 - 0.5;
    int2 baseTile = int2(floor(tileF));
    float planeTol = max(sp.temporalAndFilter.y, 0.005 * depth);
    float normalCosMin = sp.temporalAndFilter.z;

    float3 sumIrr = float3(0.0);
    float sumW = 0.0;
    float sumConfW = 0.0;

    for (int dy = 0; dy <= 1; ++dy) {
        for (int dx = 0; dx <= 1; ++dx) {
            int2 t = baseTile + int2(dx, dy);
            if (t.x < 0 || t.y < 0 || t.x >= tiles.x || t.y >= tiles.y) continue;
            uint idx = uint(t.y) * sp.screenAndTiles.z + uint(t.x);
            uint2 normSurf = screenAnchors[idx].normalAndSurface;
            if ((normSurf.y & 0x10000u) == 0u) continue;
            float4 posDepth = screenAnchors[idx].worldPosAndDepth;
            if (posDepth.w <= 0.0) continue;
            float3 aN = unpackOctNormal16(normSurf.x);
            float nDot = dot(aN, worldN);
            if (nDot < normalCosMin) continue;
            float planeOff = abs(dot(posDepth.xyz - worldPos, worldN));
            if (planeOff > planeTol) continue;
            float zRel = abs(posDepth.w - depth) / max(depth, 0.1);
            if (zRel > 0.10) continue;

            uint localOff = (normSurf.y >> 8u) & 0xFFu;
            float2 aPx = float2(t * 16 + int2(localOff & 0xFu, localOff >> 4u)) + 0.5;
            float2 dPx = (float2(pixel) + 0.5 - aPx) / 16.0;
            float spatialW = exp(-1.5 * dot(dPx, dPx));
            float planeW = saturate(1.0 - planeOff / planeTol);
            float normW = saturate((nDot - normalCosMin) / max(1.0 - normalCosMin, 1e-3));
            float4 irrC = unpackHalf4(screenAnchors[idx].irradianceAndConf);
            float w = spatialW * planeW * normW * saturate(irrC.a);
            sumIrr += irrC.rgb * w;
            sumW += w;
            sumConfW += 1.5 * w;
        }
    }

    if (sumW < 1e-4) {
        int2 centerTile = clamp(pixel / 16, int2(0), tiles - 1);
        for (int dy = -1; dy <= 1; ++dy) {
            for (int dx = -1; dx <= 1; ++dx) {
                int2 t = centerTile + int2(dx, dy);
                if (t.x < 0 || t.y < 0 || t.x >= tiles.x || t.y >= tiles.y) continue;
                uint idx = uint(t.y) * sp.screenAndTiles.z + uint(t.x);
                uint2 normSurf = screenAnchors[idx].normalAndSurface;
                if ((normSurf.y & 0x10000u) == 0u) continue;
                float4 posDepth = screenAnchors[idx].worldPosAndDepth;
                if (posDepth.w <= 0.0) continue;
                float3 aN = unpackOctNormal16(normSurf.x);
                float nDot = dot(aN, worldN);
                if (nDot < normalCosMin) continue;
                float planeOff = abs(dot(posDepth.xyz - worldPos, worldN));
                if (planeOff > planeTol) continue;
                float zRel = abs(posDepth.w - depth) / max(depth, 0.1);
                if (zRel > 0.10) continue;

                uint localOff = (normSurf.y >> 8u) & 0xFFu;
                float2 aPx = float2(t * 16 + int2(localOff & 0xFu, localOff >> 4u)) + 0.5;
                float2 dPx = (float2(pixel) + 0.5 - aPx) / 16.0;
                float spatialW = exp(-0.85 * dot(dPx, dPx));
                float planeW = saturate(1.0 - planeOff / planeTol);
                float normW = saturate((nDot - normalCosMin) / max(1.0 - normalCosMin, 1e-3));
                float4 irrC = unpackHalf4(screenAnchors[idx].irradianceAndConf);
                float w = spatialW * planeW * normW * saturate(irrC.a);
                sumIrr += irrC.rgb * w;
                sumW += w;
                sumConfW += 1.5 * w;
            }
        }
    }

    if (sumW <= 1e-6) return float4(0.0);
    return float4(max(sumIrr / sumW, float3(0.0)), saturate(sumConfW));
}

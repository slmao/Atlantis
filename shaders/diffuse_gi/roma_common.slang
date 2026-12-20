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
    uint flags;  // bit 0: dualZ (1 = ROMA-2Z, 0 = ROMA-1Z)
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
    float4 gridOriginAndSpacing;   // xyz = gridOrigin, w = spacing
    uint4 gridDimsAndTotal;        // xyz = (gx, gy, gz), w = totalSlots
    float4 volumeCenterAndHalf;    // xyz = bomCenter, w = bomHalfExtent
    uint4 romaInfo;                // x = resolution, y = wordsPerColumn, z = surfaceRectCount, w = surfaceAtlasRes
    float4 emitterCenterAndHalfU;  // xyz = lightCenter, w = halfU
    float4 emitterUAndHalfV;       // xyz = lightU, w = halfV
    float4 emitterVAndScale;       // xyz = lightV, w = lightIntensityScale
    float4 probeTuning;            // x = dMax, y = momentExponent, z = chebyshevGamma, w = varianceFloor
    float4 biasAndTemporal;        // x = normalBias, y = viewBias, z = temporalBlend, w = constantOverride (<0 off)
    uint4 frameState;              // x = frameIndex, y = lightingVersion, z = updateStride, w = updatePhase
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

// Core Vulkan 1.0 FP16 pack/unpack using pure 32-bit uint ops (no Int16/Float16 SPIR-V capability).
uint floatToHalfBits(float value) {
    uint bits = asuint(value);
    uint sign = (bits >> 16u) & 0x8000u;
    uint exp = (bits >> 23u) & 0xFFu;
    uint mant = bits & 0x7FFFFFu;
    if (exp == 0xFFu) return sign | 0x7C00u | (mant != 0u ? 1u : 0u);
    int newExp = int(exp) - 127 + 15;
    if (newExp >= 31) return sign | 0x7BFFu;
    if (newExp <= 0) {
        if (newExp < -10) return sign;
        uint shift = uint(1 - newExp + 13);
        return sign | ((mant | 0x800000u) >> shift);
    }
    uint rounded = (mant + 0x1000u) >> 13u;
    if (rounded == 0x400u) return sign | (uint(newExp + 1) << 10u);
    return sign | (uint(newExp) << 10u) | rounded;
}

float halfBitsToFloat(uint h) {
    uint sign = (h & 0x8000u) << 16u;
    uint exp = (h >> 10u) & 0x1Fu;
    uint mant = h & 0x3FFu;
    if (exp == 0u) {
        if (mant == 0u) return asfloat(sign);
        float sub = float(mant) * 5.9604644775390625e-8;
        return sign != 0u ? -sub : sub;
    }
    if (exp == 31u) return asfloat(sign | 0x7F800000u | (mant << 13u));
    return asfloat(sign | ((exp + 112u) << 23u) | (mant << 13u));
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
    bool outX = (p.x < 0 || p.x >= dim);
    bool outY = (p.y < 0 || p.y >= dim);
    if (outX && outY) return int2(p.x < 0 ? dim - 1 : 0, p.y < 0 ? dim - 1 : 0);
    if (outX) {
        p.x = clamp(p.x, 0, dim - 1);
        p.y = dim - 1 - clamp(p.y, 0, dim - 1);
    } else if (outY) {
        p.y = clamp(p.y, 0, dim - 1);
        p.x = dim - 1 - clamp(p.x, 0, dim - 1);
    }
    return p;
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

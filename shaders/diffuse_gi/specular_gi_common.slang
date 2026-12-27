#ifndef ATLANTIS_SPECULAR_GI_COMMON_SLANG
#define ATLANTIS_SPECULAR_GI_COMMON_SLANG

// Spec 0309 / ADR 0343: Shared layouts, RGB9E5+meta packing, Heitz GGX VNDF sampling & parallax helpers.
#include "roma_common.slang"

static const uint kSpecFlagHasSurfaceCache   = 1u << 0u;
static const uint kSpecFlagHasFarCascade     = 1u << 1u;
static const uint kSpecFlagHasSkyEnv         = 1u << 2u;
static const uint kSpecFlagHistoryValid      = 1u << 3u;
static const uint kSpecFlagColorHistoryValid = 1u << 4u;
static const uint kSpecFlagResetHistory      = 1u << 5u;
static const uint kSpecFlagHasMotionVectors  = 1u << 6u;
static const uint kSpecFlagDynamicLighting   = 1u << 7u;
static const uint kSpecFlagQuarterRes        = 1u << 8u;

static const uint kSpecFilterFlagSkipVarWrite = 1u << 0u;

// Spec 0335 / ADR 0369: 16-byte push constant driving 2-pass variance-guided SVGF A-Trous filter.
struct SpecularFilterPush {
    uint stepSize;
    uint passIndex;
    uint flags;
    uint pad;
};

static const uint kSpecHitSky   = 0u;
static const uint kSpecHitSsr   = 1u;
static const uint kSpecHitRoma  = 2u;
static const uint kSpecHitFar   = 3u;

// 256-byte GPU parameter block mirrored verbatim by renderer::SpecularGiParamsGpu.
struct SpecularGiParams {
    float4x4 prevViewProj;             // 0..63
    float4x4 prevClipFromCurrentView;  // 64..127
    float4   viewRow0AndExposure;      // 128..143: {viewRow0.xyz, exposureScale}
    float4   viewRow1AndMaxRough;      // 144..159: {viewRow1.xyz, maxRoughness}
    float4   viewRow2AndOverride;      // 160..175: {viewRow2.xyz, constOverride}
    float4   projection;               // 176..191: {1/P[0][0], 1/P[1][1], P[2][2], P[2][3]}
    float4   camPosAndProjOffX;        // 192..207: {camWorldPos.xyz, P[0][2]}
    uint4    extentAndHalf;            // 208..223: {width, height, halfW, halfH}
    uint4    frameAndFlags;            // 224..239: {frameIndex, lightingVersion, flags, maxSsrSteps}
    float4   tuningAndProjOffY;        // 240..255: {ssrMaxDist, thicknessRel, P[1][2], fireflyClamp}
};

struct UnpackedSpecSample {
    float3 radiance;
    float  hitDist;
    float  confidence;
    uint   age;
    uint   hitSource;
};

uint2 packSpecSample(float3 rad, float hitDist, float confidence, uint age, uint hitSource) {
    uint w0 = packRgb9e5(max(rad, float3(0.0)));
    uint hDist = packHalf2(float2(clamp(hitDist, 0.0, 256.0), 0.0)) & 0xFFFFu;
    uint c8 = uint(clamp(round(saturate(confidence) * 255.0), 0.0, 255.0));
    uint a6 = min(age, 63u);
    uint src2 = hitSource & 3u;
    uint w1 = hDist | (c8 << 16u) | (a6 << 24u) | (src2 << 30u);
    return uint2(w0, w1);
}

UnpackedSpecSample unpackSpecSample(uint2 packed) {
    UnpackedSpecSample s;
    s.radiance = unpackRgb9e5(packed.x);
    s.hitDist = unpackHalf2(packed.y & 0xFFFFu).x;
    s.confidence = float((packed.y >> 16u) & 0xFFu) * (1.0 / 255.0);
    s.age = (packed.y >> 24u) & 0x3Fu;
    s.hitSource = (packed.y >> 30u) & 3u;
    return s;
}

float specularGiRoughnessWeight(float roughness, float maxRoughness) {
    float fadeStart = maxRoughness * 0.75;
    return 1.0 - smoothstep(fadeStart, maxRoughness, roughness);
}

int specTraceScale(uint flags) {
    return ((flags & kSpecFlagQuarterRes) != 0u) ? 4 : 2;
}

// Shared sub-pixel offset ensuring trace, filter, and compose read identical G-buffer samples.
int2 specTraceSubpixelOffset(float baseRough, uint frameIdx, int scale = 2) {
    if (baseRough < 0.12) return int2(0, 0);
    if (scale >= 4) {
        uint x = ((frameIdx & 1u) << 1u) | ((frameIdx >> 2u) & 1u);
        uint y = (((frameIdx >> 1u) & 1u) << 1u) | ((frameIdx >> 3u) & 1u);
        return int2(int(x), int(y));
    }
    return int2(int(frameIdx & 1u), int((frameIdx >> 1u) & 1u));
}

float2 specHashR2(uint2 p, uint frameIdx) {
    uint h = (p.x * 73856093u) ^ (p.y * 19349663u);
    h = (h ^ (h >> 16u)) * 0x45d9f3bu;
    h = h ^ (h >> 16u);
    float2 base = float2(float(h & 0xFFFFu), float((h >> 16u) & 0xFFFFu)) * (1.0 / 65536.0);
    return frac(base + float(frameIdx & 255u) * float2(0.7548776662, 0.5698402909));
}

// Heitz (2018) isotropic GGX VNDF reflection direction with 0.85 lobe trim for firefly suppression.
float3 sampleGgxVndfWorld(float3 N, float3 V, float roughness, float2 u) {
    if (roughness < 0.05) return reflect(-V, N);
    float alpha = clamp(roughness * roughness, 0.002, 0.95);
    float3 up = abs(N.y) < 0.999 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 T = normalize(cross(up, N));
    float3 B = cross(N, T);

    float3 Ve = float3(dot(V, T), dot(V, B), max(dot(V, N), 1e-4));
    float3 Vh = normalize(float3(alpha * Ve.x, alpha * Ve.y, Ve.z));
    float lensq = Vh.x * Vh.x + Vh.y * Vh.y;
    float3 T1 = lensq > 1e-7 ? float3(-Vh.y, Vh.x, 0.0) * rsqrt(lensq) : float3(1.0, 0.0, 0.0);
    float3 T2 = cross(Vh, T1);

    float r = sqrt(saturate(u.x * 0.85));
    float phi = (2.0 * kRomaPi) * u.y;
    float t1 = r * cos(phi);
    float t2 = r * sin(phi);
    float s = 0.5 * (1.0 + Vh.z);
    t2 = (1.0 - s) * sqrt(max(1.0 - t1 * t1, 0.0)) + s * t2;

    float3 Nh = t1 * T1 + t2 * T2 + sqrt(max(0.0, 1.0 - t1 * t1 - t2 * t2)) * Vh;
    float3 Ne = normalize(float3(alpha * Nh.x, alpha * Nh.y, max(0.0, Nh.z)));
    float3 H = normalize(T * Ne.x + B * Ne.y + N * Ne.z);
    float3 L = reflect(-V, H);
    if (dot(L, N) <= 0.01) {
        L = reflect(-V, N);
    }
    return normalize(L);
}

float3 specClampRadianceHsv(float3 color, float maxVal) {
    float3 c = max(color, float3(0.0));
    float v = max(c.r, max(c.g, c.b));
    if (v > maxVal && v > 1e-6) c *= (maxVal / v);
    return c;
}

uint specVarianceStrideUints(uint halfW) {
    return (halfW + 1u) >> 1u;
}

float loadSpecVariance(StructuredBuffer<uint> varBuf, int2 hp, uint halfW) {
    uint word = varBuf[uint(hp.y) * specVarianceStrideUints(halfW) + (uint(hp.x) >> 1u)];
    float2 pair = unpackHalf2(word);
    float v = ((uint(hp.x) & 1u) == 0u) ? pair.x : pair.y;
    return isfinite(v) ? max(v, 0.0) : 0.0;
}

uint encodeSpecVarianceHalf16(float v) {
    float clamped = isfinite(v) ? clamp(v, 0.0, 65000.0) : 0.0;
    return packHalf2(float2(clamped, 0.0)) & 0xFFFFu;
}

#endif

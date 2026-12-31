// Spec 0349 / ADR 0383: Shared Froxel volumetric fog structures, exponential slicing, phase & SSBO sampling.
#ifndef ATLANTIS_VOLUMETRIC_FOG_COMMON_SLANG
#define ATLANTIS_VOLUMETRIC_FOG_COMMON_SLANG

#include "../diffuse_gi/roma_common.slang"

static const uint kVolFogFlagHasShadowMap   = 1u << 0;
static const uint kVolFogFlagHasLocalShadow = 1u << 1;
static const uint kVolFogFlagHasWorldProbe  = 1u << 2;
static const uint kVolFogFlagHistoryValid   = 1u << 3;
static const uint kVolFogFlagBlackSky       = 1u << 4;
static const uint kVolFogFlagHasBom         = 1u << 5;

// 256-byte parameter block uploaded per frame (matches atlantis::renderer::VolumetricFogParamsGpu).
struct VolumetricFogParams {
    float4x4 prevViewProj;          // unjittered previous clip from world
    float4x4 currView;              // world -> view (upper 3x3 transpose = view -> world)
    float4   projParams;            // {1/P[0][0], 1/P[1][1], zNear, invLogRatio}
    float4   camPosAndMaxDist;      // {camWorldPos.xyz, zFar}
    uint4    gridAndFrame;          // {gridX, gridY, gridZ, frameIndex}
    uint4    flagsAndSlots;         // {flags, localShadowPointSlot, 0, 0}
    float4   albedoAndDensity;      // {albedo.rgb, density * extinctionScale}
    float4   heightAndPhase;        // {heightBase, heightFalloff, anisotropy, giContribution}
    float4   scalesAndTemporal;     // {sunScatteringScale, localLightScatteringScale, temporalBlend, affectSky}
    float4   ambientEmissionAndPad; // {ambientEmission.rgb, 0.0}
};

// 64-byte push constant for in-place fullscreen PremultipliedAlpha composition.
struct VolumetricFogComposePush {
    uint4  gridAndFrame;  // {gridX, gridY, gridZ, frameIndex}
    float4 depthParams;   // {zNear, invLogRatio, P[2][2], P[2][3]}
    float4 screenAndSky;  // {invWidth, invHeight, affectSky, ditherScale}
    uint4  flagsAndPad;   // {flags, 0, 0, 0}
};

float volFogSliceToDepth(float sliceF, uint gridZ, float zNear, float zFar) {
    float t = clamp(sliceF / max(float(gridZ), 1.0), 0.0, 1.0);
    return zNear * pow(max(zFar / max(zNear, 1e-4), 1.0001), t);
}

float volFogDepthToSlice(float viewZ, uint gridZ, float zNear, float invLogRatio) {
    float ratio = max(viewZ, zNear) / max(zNear, 1e-4);
    return clamp(log2(ratio) * invLogRatio * float(gridZ), 0.0, float(gridZ));
}

// Energy-conserving Henyey-Greenstein phase function (integral over 4*pi steradians == 1).
float volFogPhaseHG(float cosTheta, float g) {
    float gc = clamp(g, -0.9, 0.9);
    float g2 = gc * gc;
    float denom = max(1.0 + g2 - 2.0 * gc * cosTheta, 1e-4);
    return (1.0 - g2) / (4.0 * kRomaPi * denom * sqrt(denom));
}

// Interleaved gradient noise in [0, 1) for temporal sub-froxel dithering.
float volFogIgn(float2 pixel, uint frameIndex) {
    float2 p = pixel + float2(float(frameIndex & 63u) * 5.588238, float(frameIndex & 63u) * 5.588238);
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
}

uint volFogIndex(uint x, uint y, uint z, uint3 dims) {
    return (z * dims.y + y) * dims.x + x;
}

// Manual 3D trilinear lookup into a flat uint2-packed fp16x4 Froxel SSBO.
float4 sampleFroxelTrilinear(StructuredBuffer<uint2> gridBuf, float3 uvw, uint3 dims) {
    float3 coord = clamp(uvw * float3(dims) - 0.5, float3(0.0), float3(dims) - 1.0);
    int3 c0 = int3(floor(coord));
    int3 c1 = min(c0 + 1, int3(dims) - 1);
    float3 f = saturate(coord - float3(c0));

    float4 v000 = unpackHalf4(gridBuf[volFogIndex(uint(c0.x), uint(c0.y), uint(c0.z), dims)]);
    float4 v100 = unpackHalf4(gridBuf[volFogIndex(uint(c1.x), uint(c0.y), uint(c0.z), dims)]);
    float4 v010 = unpackHalf4(gridBuf[volFogIndex(uint(c0.x), uint(c1.y), uint(c0.z), dims)]);
    float4 v110 = unpackHalf4(gridBuf[volFogIndex(uint(c1.x), uint(c1.y), uint(c0.z), dims)]);
    float4 v001 = unpackHalf4(gridBuf[volFogIndex(uint(c0.x), uint(c0.y), uint(c1.z), dims)]);
    float4 v101 = unpackHalf4(gridBuf[volFogIndex(uint(c1.x), uint(c0.y), uint(c1.z), dims)]);
    float4 v011 = unpackHalf4(gridBuf[volFogIndex(uint(c0.x), uint(c1.y), uint(c1.z), dims)]);
    float4 v111 = unpackHalf4(gridBuf[volFogIndex(uint(c1.x), uint(c1.y), uint(c1.z), dims)]);

    float4 x00 = lerp(v000, v100, f.x);
    float4 x10 = lerp(v010, v110, f.x);
    float4 x01 = lerp(v001, v101, f.x);
    float4 x11 = lerp(v011, v111, f.x);
    float4 y0 = lerp(x00, x10, f.y);
    float4 y1 = lerp(x01, x11, f.y);
    return lerp(y0, y1, f.z);
}

#endif

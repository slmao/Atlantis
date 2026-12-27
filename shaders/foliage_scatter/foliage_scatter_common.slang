#ifndef ATLANTIS_FOLIAGE_SCATTER_COMMON_SLANG
#define ATLANTIS_FOLIAGE_SCATTER_COMMON_SLANG

// Spec 0341 / ADR 0375: shared GPU structs for compute-culled procedural multi-blade foliage scatter.

struct FoliageSpeciesGpu {
    // x: widthMeters, y: heightMinMeters, z: heightMaxMeters, w: fadeStartMeters
    float4 sizeAndFade;
    // x: maxDistanceMeters, y: windAmplitude, z: rootTerrainBlend, w: densityScale
    float4 rangeAndWind;
    // rgb: baseColorLinear, a: bladeStyle (0=meadow, 1=reed, 2=weed, 3=wheat)
    float4 baseColorAndStyle;
    // rgb: tipColorLinear, a: roughness
    float4 tipColorAndRoughness;
};

struct FoliageFieldUniformGpu {
    float4x4 viewProj;
    // x: minX, y: minZ, z: maxX, w: maxZ
    float4 boundsMinMaxXZ;
    // x: heightMinY, y: heightMaxY, z: gridSpacing, w: gridHalfCells
    float4 heightAndGrid;
    // xyz: cameraWorldPos, w: originCellX (as float)
    float4 cameraAndOriginX;
    // x: originCellZ (as float), y: maxInstances (as float), z: globalDensity, w: indexCount (as float)
    float4 originZAndLimits;
    // x: seed, y: minHeightFade, z: reserved, w: reserved
    float4 extraParams;
    FoliageSpeciesGpu species[4];
};

// Compact 32 B per-instance record (pure 32-bit packing -> zero SPIR-V Int16/Float16 capability).
struct FoliageInstanceGpu {
    float3 worldPos;
    float yaw;
    // lo16: width (0.0001 m units), hi16: height (0.0001 m units)
    uint sizePacked;
    // rgba8: linear root RGB + rootAo in A
    uint rootColorRgba8;
    // rgba8: linear tip RGB + windAmplitude (0..2 m) in A
    uint tipColorRgba8;
    // bits 0..1: style, 2..9: roughness, 10..17: windPhase, 18..25: fadeScale, 26..31: leanRand
    uint styleMetaPacked;
};

struct FoliageScatterPushConstants {
    // x: materialClass (6.0), y: normalUpBias (0.65), z: rootAo (0.42), w: windScale (1.0)
    float4 shadingParams;
    // xyz: forward sunDir, w: forward sunIntensity
    float4 forwardSunDir;
};

uint foliagePackUnorm8x4(float4 v) {
    uint4 q = uint4(clamp(v, 0.0, 1.0) * 255.0 + 0.5);
    return (q.x & 0xFFu) | ((q.y & 0xFFu) << 8u) | ((q.z & 0xFFu) << 16u) | ((q.w & 0xFFu) << 24u);
}

float4 foliageUnpackUnorm8x4(uint p) {
    return float4(float(p & 0xFFu), float((p >> 8u) & 0xFFu), float((p >> 16u) & 0xFFu), float((p >> 24u) & 0xFFu)) *
           (1.0 / 255.0);
}

#endif

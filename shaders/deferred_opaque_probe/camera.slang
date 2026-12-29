#include "../common/local_light_spot.slang"
#include "../common/vegetation_wind.slang"
#include "../common/aerial_fog.slang"
#include "../common/procedural_sky.slang"

struct DirectionalLightGpu {
    float3 direction;
    float shadowPcf;
    float3 color;
    float intensity;
};

struct PointLightGpu {
    float3 position;
    float range;
    float3 color;
    float intensity;
};

// Plan 0043 Milestone 2 (Spec 0043 R4, ADR-0091 Decision 3): the camera
// uniform's last region, mirroring scene_extraction.h's FogData --
// density shares color's 16-byte slot; 32 bytes at offset 2512.
struct FogData {
    float3 color;
    float density;
    float height;
    float heightFalloff;
    float maxOpacity;
    float sunInscatter;  // Spec 0342: repurposed trailing pad (0.0 = off, bit-identical)
};

struct CameraUniform {
    float4x4 view;
    float4x4 projection;
    uint directionalLightCount;
    uint pointLightCount;
    uint2 _pad1;
    DirectionalLightGpu directionalLights[1];
    // Plan 0040 (ADR-0088): 4 -> 64 point lights (kMaxPointLights); every
    // offset after this array moves +1920 bytes (cameraWorldPosition
    // 304 -> 2224, light-space pair 464 -> 2384, block 592 -> 2512).
    PointLightGpu pointLights[64];
    float3 cameraWorldPosition;
    float _pad2;
    float4 irradianceSh[9];
    float4x4 lightSpaceView;
    float4x4 lightSpaceProjection;
    // Plan 0043: density 0 means fog off (every writer writes this tail).
    FogData fog;
    // Plan 0061 Stage 2 (ADR-0122 D2): the cluster light masks after FogData, mirroring
    // scene_extraction.h's ClusterLightData -- cluster c's 64-bit mask is clusterMasks[c / 2].xy
    // (c even) or .zw (c odd); grid 12x7x16 = 1344 clusters, 672 uint4.
    uint4 clusterGrid;
    float4 clusterSlicing;
    uint4 clusterMasks[672];
    // Spec 0230 / ADR 0271: 4-cascade directional shadow tail (320 bytes at offset 13328).
    float4x4 shadowCascadeViewProjection[4];
    float4 shadowCascadeSplits;
    float4 shadowCascadeTexelWorldSize;
    float4 shadowCascadeDepthSpan;
    float4 shadowCascadeParams;
    // Spec 0289 / ADR 0326 D1, D3: spot-cone parameters (1024 B @ 13648) + global wind (32 B @ 14672).
    SpotConeGpu spotCones[64];
    VegetationWindData vegetationWind;
    // Spec 0355 / ADR 0389: procedural sky & drifting cloud shadow parameters (112 B @ 14704).
    SkyAtmosphereData skyAtmosphere;
#ifdef ATLANTIS_PLANAR_REFLECTION
    float4 planarScreenToUv;
#endif
};

[[vk::binding(0, 0)]]
ConstantBuffer<CameraUniform> camera;

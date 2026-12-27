// Spec 0336 / ADR 0370: Deferred G-Buffer writer for MaterialKind::PbrTerrainSplatArray.
// Tags bit 3 (materialClass + 8.0) in records[2].a so TerrainBaseBlend skips terrain pixels.

#include "../common/terrain_splat_array.slang"
#include "records.slang"

[[vk::push_constant]] ConstantBuffer<TerrainSplatArrayPushConstants> material;

struct Varying {
    float4 position : SV_Position;
    float3 worldPosition;
    float3 worldNormal;
    float2 uv;
    float3 worldTangent;
    float tangentHandedness;
};

[[vk::binding(1, 0)]] Sampler2D splatWeight0Sampler;
[[vk::binding(2, 0)]] Sampler2D splatWeight1Sampler;
[[vk::binding(3, 0)]] Sampler2D macroTintSampler;
[[vk::binding(4, 0)]] Sampler2DArray layerAlbedoHeightArray;
[[vk::binding(5, 0)]] Sampler2DArray layerNormalArray;
[[vk::binding(6, 0)]] Sampler2DArray layerArmArray;

[shader("fragment")]
OpaqueRecords fragmentMain(Varying input) {
    TerrainSplatArraySurface s = evaluateTerrainSplatArraySurface(
        splatWeight0Sampler, splatWeight1Sampler, macroTintSampler, layerAlbedoHeightArray, layerNormalArray,
        layerArmArray, input.uv, input.worldPosition, input.worldNormal, input.worldTangent, input.tangentHandedness,
        material);
    return {
        float4(s.baseColor, s.ao),
        float4(encodeOctahedralNormal(s.normal), s.roughness, s.metallic),
        float4(0.0, 0.0, 0.0, material.splatParams.w + 8.0),
    };
}

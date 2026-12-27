// Spec 0313 / ADR 0347: Deferred G-Buffer writer for MaterialKind::PbrTerrainSplat.
// Writes blended 4-layer height-splatted albedo, AO, octahedral normal, roughness,
// and metallic into the standard 3-target RGBA16F G-Buffer so terrain automatically
// receives 4-cascade CSM, GTAO, Diffuse/Specular GI, dynamic lights, fog, decals,
// water refraction, and screen-space contact shadows.

#include "../common/terrain_splat.slang"
#include "records.slang"

[[vk::push_constant]] ConstantBuffer<TerrainSplatPushConstants> material;

struct Varying {
    float4 position : SV_Position;
    float3 worldPosition;
    float3 worldNormal;
    float2 uv;
    float3 worldTangent;
    float tangentHandedness;
};

[[vk::binding(1, 0)]] Sampler2D splatWeightSampler;
[[vk::binding(2, 0)]] Sampler2D macroTintSampler;
[[vk::binding(3, 0)]] Sampler2D layerAlbedoHeightAtlas;
[[vk::binding(4, 0)]] Sampler2D layerNormalAtlas;
[[vk::binding(5, 0)]] Sampler2D layerArmAtlas;

[shader("fragment")]
OpaqueRecords fragmentMain(Varying input) {
    TerrainSplatSurface s = evaluateTerrainSplatSurface(
        splatWeightSampler, macroTintSampler, layerAlbedoHeightAtlas, layerNormalAtlas, layerArmAtlas, input.uv,
        input.worldPosition, input.worldNormal, input.worldTangent, input.tangentHandedness, material);
    return {
        float4(s.baseColor, s.ao),
        float4(encodeOctahedralNormal(s.normal), s.roughness, s.metallic),
        float4(0.0, 0.0, 0.0, material.splatParams.w + 8.0),
    };
}

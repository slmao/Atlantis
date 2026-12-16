#include "../common/pbr_surface.slang"
#include "records.slang"

struct CameraUniform {
    float4x4 view;
    float4x4 projection;
};
[[vk::binding(0, 0)]] ConstantBuffer<CameraUniform> camera;

struct PushConstants {
    float4x4 objectToWorld;
    float4 baseColorFactor;
    float metallicFactor;
    float roughnessFactor;
    float materialClass;
    float mirrorBackfaceNormal;
    float3 emissiveFactor;
    float alphaCutoff;
};
[[vk::push_constant]] ConstantBuffer<PushConstants> material;

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float2 uv;
    [[vk::location(2)]] float3 normal;
#if PROBE_NORMAL
    [[vk::location(3)]] float4 tangent;
#endif
};
struct Varying {
    float4 position : SV_Position;
    float3 worldPosition;
    float3 worldNormal;
    float2 uv;
#if PROBE_NORMAL
    float3 worldTangent;
    float tangentHandedness;
#endif
};

[[vk::binding(1, 0)]] Sampler2D baseColorSampler;
#if PROBE_NORMAL
[[vk::binding(2, 0)]] Sampler2D normalSampler;
#endif
#if PROBE_MR
[[vk::binding(2 + PROBE_NORMAL, 0)]] Sampler2D mrSampler;
#endif
#if PROBE_AO
[[vk::binding(2 + PROBE_NORMAL + PROBE_MR, 0)]] Sampler2D occlusionSampler;
#endif
[[vk::binding(2 + PROBE_NORMAL + PROBE_MR + PROBE_AO, 0)]] Sampler2D emissionSampler;

#include "record_vertex.slang"

[shader("fragment")]
OpaqueRecords fragmentMain(Varying input, bool frontFacing : SV_IsFrontFace) {
    float4 base = evaluatePbrBaseColor(baseColorSampler.Sample(input.uv), material.baseColorFactor);
    if (base.a < material.alphaCutoff) discard;

    float2 factors = evaluatePbrFactors(material.metallicFactor, material.roughnessFactor);
#if PROBE_MR
    float4 packed = mrSampler.Sample(input.uv);
    factors.x *= packed.b;
    factors.y *= packed.g;
#endif
    float3 normal = normalize(input.worldNormal);
#if PROBE_NORMAL
    float3 tangent = normalize(input.worldTangent - normal * dot(normal, input.worldTangent));
    float3 bitangent = cross(normal, tangent) * input.tangentHandedness;
    bool mirror = !frontFacing && material.mirrorBackfaceNormal == 1.0;
    normal = evaluatePbrNormal(normalSampler.Sample(input.uv).rgb * 2.0 - 1.0, tangent, bitangent,
                               mirror ? -normal : normal);
#endif
#if PROBE_AO
    float ao = occlusionSampler.Sample(input.uv).r;
#else
    float ao = 1.0;
#endif
    float3 emissive = evaluatePbrEmission(material.emissiveFactor, emissionSampler.Sample(input.uv).rgb);
    return {float4(base.rgb, ao), float4(encodeOctahedralNormal(normal), factors.y, factors.x),
            float4(emissive, material.materialClass)};
}

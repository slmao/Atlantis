// Spec 0247 / ADR 0288 D1, D3: hardware-instanced directional shadow caster
// vertex variants reading column-major objectToWorld from binding 1 (locations 4..7).

#include "../common/vegetation_wind.slang"

float4x4 instanceMatrix(float4 col0, float4 col1, float4 col2, float4 col3) {
    return transpose(float4x4(col0, col1, col2, col3));
}

#if defined(ATLANTIS_INSTANCED_SHADOW_UBO)
struct LightSpaceUniform {
    float4x4 view;
    float4x4 projection;
};

[[vk::binding(0, 0)]]
ConstantBuffer<LightSpaceUniform> lightSpace;

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(4)]] float4 instanceCol0;
    [[vk::location(5)]] float4 instanceCol1;
    [[vk::location(6)]] float4 instanceCol2;
    [[vk::location(7)]] float4 instanceCol3;
};

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    float4 worldPos = mul(objectToWorld, float4(input.position, 1.0));
    return mul(lightSpace.projection, mul(lightSpace.view, worldPos));
}
#elif defined(ATLANTIS_INSTANCED_SHADOW_CLIP)
// Spec 0289 / ADR 0326 D3: 112 B push constants (64 B viewProjection + 48 B wind payload <= 128 B floor).
struct PushConstants {
    float4x4 viewProjection;
    float4 windDirStrengthTime;
    float4 windParamsEffective;
    float windAmplitude;
    float windHeightAnchor;
    float2 _windPad;
};

[[vk::push_constant]]
ConstantBuffer<PushConstants> pushConstants;

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(4)]] float4 instanceCol0;
    [[vk::location(5)]] float4 instanceCol1;
    [[vk::location(6)]] float4 instanceCol2;
    [[vk::location(7)]] float4 instanceCol3;
};

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    float4 worldPos = mul(objectToWorld, float4(input.position, 1.0));
    float3 rootWorld = mul(objectToWorld, float4(0.0, 0.0, 0.0, 1.0)).xyz;
    worldPos.xyz = applyVegetationWindCore(worldPos.xyz, input.position, rootWorld,
                                           pushConstants.windDirStrengthTime, pushConstants.windParamsEffective,
                                           pushConstants.windAmplitude, pushConstants.windHeightAnchor);
    return mul(pushConstants.viewProjection, worldPos);
}
#elif defined(ATLANTIS_INSTANCED_SHADOW_MASK)
// Spec 0289 / ADR 0326 D3: 112 B push constants (reuses _pad.xy at 72..79 for windAmplitude/heightAnchor;
// shadow_cast_mask.slang fragment shader reads only alphaCutoff@64 and baseColorAlpha@68).
struct PushConstants {
    float4x4 viewProjection;
    float alphaCutoff;
    float baseColorAlpha;
    float windAmplitude;
    float windHeightAnchor;
    float4 windDirStrengthTime;
    float4 windParamsEffective;
};

[[vk::push_constant]]
ConstantBuffer<PushConstants> pushConstants;

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float2 uv;
    [[vk::location(4)]] float4 instanceCol0;
    [[vk::location(5)]] float4 instanceCol1;
    [[vk::location(6)]] float4 instanceCol2;
    [[vk::location(7)]] float4 instanceCol3;
};

struct Varying {
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    float4 worldPos = mul(objectToWorld, float4(input.position, 1.0));
    float3 rootWorld = mul(objectToWorld, float4(0.0, 0.0, 0.0, 1.0)).xyz;
    worldPos.xyz = applyVegetationWindCore(worldPos.xyz, input.position, rootWorld,
                                           pushConstants.windDirStrengthTime, pushConstants.windParamsEffective,
                                           pushConstants.windAmplitude, pushConstants.windHeightAnchor);
    output.position = mul(pushConstants.viewProjection, worldPos);
    output.uv = input.uv;
    return output;
}
#else
#error "Define one of ATLANTIS_INSTANCED_SHADOW_UBO, ATLANTIS_INSTANCED_SHADOW_CLIP, or ATLANTIS_INSTANCED_SHADOW_MASK"
#endif

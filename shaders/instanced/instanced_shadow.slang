// Spec 0247 / ADR 0288 D1, D3: hardware-instanced directional shadow caster
// vertex variants reading column-major objectToWorld from binding 1 (locations 4..7).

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
struct PushConstants {
    float4x4 viewProjection;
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
    return mul(pushConstants.viewProjection, worldPos);
}
#elif defined(ATLANTIS_INSTANCED_SHADOW_MASK)
struct PushConstants {
    float4x4 viewProjection;
    float alphaCutoff;
    float baseColorAlpha;
    float2 _pad;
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
    output.position = mul(pushConstants.viewProjection, worldPos);
    output.uv = input.uv;
    return output;
}
#else
#error "Define one of ATLANTIS_INSTANCED_SHADOW_UBO, ATLANTIS_INSTANCED_SHADOW_CLIP, or ATLANTIS_INSTANCED_SHADOW_MASK"
#endif

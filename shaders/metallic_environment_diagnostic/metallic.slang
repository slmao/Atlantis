struct CameraUniform {
    float4x4 view;
    float4x4 projection;
    float4 parameters;
};

struct PushConstants {
    float4x4 objectToWorld;
};

[[vk::binding(0, 0)]] ConstantBuffer<CameraUniform> camera;
[[vk::push_constant]] ConstantBuffer<PushConstants> pushConstants;

#ifdef ATLANTIS_DIAGNOSTIC_MAP
[[vk::binding(1, 0)]] Sampler2D materialMap;
#endif

struct VertexInput {
    [[vk::location(0)]] float3 position;
#ifdef ATLANTIS_DIAGNOSTIC_MAP
    [[vk::location(1)]] float2 uv;
#endif
};

struct Varying {
    float4 position : SV_Position;
    nointerpolation float metallicFactor;
#ifdef ATLANTIS_DIAGNOSTIC_MAP
    float2 uv;
#endif
};

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    float4 worldPos4 = mul(pushConstants.objectToWorld, float4(input.position, 1.0));
    output.position = mul(camera.projection, mul(camera.view, worldPos4));
    output.metallicFactor = camera.parameters.x;
#ifdef ATLANTIS_DIAGNOSTIC_MAP
    output.uv = input.uv;
#endif
    return output;
}

[shader("fragment")]
float4 fragmentMain(Varying input) : SV_Target {
    float metallic = clamp(input.metallicFactor, 0.0, 1.0);
#ifdef ATLANTIS_DIAGNOSTIC_MAP
    metallic *= materialMap.Sample(input.uv).b;
#endif
    return float4(metallic, metallic, metallic, 1.0);
}

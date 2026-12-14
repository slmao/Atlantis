// Spec 0197 / ADR 0238 D1: test-owned probe shader verifying core Vulkan 1.0 /
// SPIR-V 1.0 specialization constants (bool + float32) on one SPIR-V binary.
[[vk::constant_id(0)]] const bool kSelectGreen = false;
[[vk::constant_id(1)]] const float kBlueChannel = 0.0;

struct PushConstants {
    float4x4 unused;
};
[[vk::push_constant]] ConstantBuffer<PushConstants> pushConstants;

struct VertexInput {
    [[vk::location(0)]] float2 clipPosition;
};

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    return float4(input.clipPosition, 0.0, 1.0);
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    return kSelectGreen ? float4(0.0, 1.0, kBlueChannel, 1.0) : float4(1.0, 0.0, kBlueChannel, 1.0);
}

struct VertexInput {
    [[vk::location(0)]] float3 position;
};

struct PushConstants {
    float4x4 objectToClip;
};

[[vk::push_constant]]
ConstantBuffer<PushConstants> pushConstants;

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    return mul(pushConstants.objectToClip, float4(input.position, 1.0));
}

[shader("fragment")]
void fragmentMain() {}

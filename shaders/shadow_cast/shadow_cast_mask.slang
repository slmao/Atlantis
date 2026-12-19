// Spec 0230 / ADR 0271: Alpha-tested directional shadow caster for MaterialAlphaMode::Mask.
// Uses unlitTexturedVertexLayout (position at 0, uv at 1), no camera UBO, one baseColor
// combined image sampler at binding 0, and 80-byte push constants.

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float2 uv;
};

struct Varying {
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

struct PushConstants {
    float4x4 objectToClip;
    float alphaCutoff;
    float baseColorAlpha;
    float2 _pad;
};

[[vk::push_constant]]
ConstantBuffer<PushConstants> pushConstants;

[[vk::binding(0, 0)]]
Sampler2D baseColorTexture;

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    output.position = mul(pushConstants.objectToClip, float4(input.position, 1.0));
    output.uv = input.uv;
    return output;
}

[shader("fragment")]
void fragmentMain(Varying input) {
    float alpha = baseColorTexture.Sample(input.uv).a * pushConstants.baseColorAlpha;
    if (alpha < pushConstants.alphaCutoff) {
        discard;
    }
}

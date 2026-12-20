// Spec 0238 / ADR 0279: 8-slot batched 2D UI overlay shader (slot 0 = white, slots 1..7 = glyph/UI textures).

struct VertexInput {
    [[vk::location(0)]] float2 position;
    [[vk::location(1)]] float2 uv;
    [[vk::location(2)]] float4 color;
};

struct Varying {
    float4 position : SV_Position;
    float2 uv;
    float4 color;
};

[[vk::binding(0, 0)]] Sampler2D uiTex0;
[[vk::binding(1, 0)]] Sampler2D uiTex1;
[[vk::binding(2, 0)]] Sampler2D uiTex2;
[[vk::binding(3, 0)]] Sampler2D uiTex3;
[[vk::binding(4, 0)]] Sampler2D uiTex4;
[[vk::binding(5, 0)]] Sampler2D uiTex5;
[[vk::binding(6, 0)]] Sampler2D uiTex6;
[[vk::binding(7, 0)]] Sampler2D uiTex7;

struct UiBatchPushConstants {
    float2 scale;
    uint linearizeVertexColor;
    uint textureSlot;
};
[[vk::push_constant]]
ConstantBuffer<UiBatchPushConstants> pushConstants;

float3 srgbToLinear(float3 c) {
    float3 low = c / 12.92;
    float3 high = pow((c + 0.055) / 1.055, float3(2.4, 2.4, 2.4));
    return float3(c.r <= 0.04045 ? low.r : high.r, c.g <= 0.04045 ? low.g : high.g, c.b <= 0.04045 ? low.b : high.b);
}

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    output.position = float4(input.position * pushConstants.scale - float2(1.0, 1.0), 0.0, 1.0);
    output.uv = input.uv;
    output.color = pushConstants.linearizeVertexColor != 0 ? float4(srgbToLinear(input.color.rgb), input.color.a)
                                                           : input.color;
    return output;
}

float4 sampleSlot(uint slot, float2 uv) {
    switch (slot) {
        case 1: return uiTex1.Sample(uv);
        case 2: return uiTex2.Sample(uv);
        case 3: return uiTex3.Sample(uv);
        case 4: return uiTex4.Sample(uv);
        case 5: return uiTex5.Sample(uv);
        case 6: return uiTex6.Sample(uv);
        case 7: return uiTex7.Sample(uv);
        default: return uiTex0.Sample(uv);
    }
}

[shader("fragment")]
float4 fragmentMain(Varying input) : SV_Target {
    return sampleSlot(pushConstants.textureSlot, input.uv) * input.color;
}

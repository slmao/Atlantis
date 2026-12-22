// Spec 0285 R4 / ADR 0322 D4: CPU-tessellated camera-facing VFX Ribbon / Trail (hard depth test).

#include "../deferred_opaque_probe/camera.slang"

struct VfxRibbonPush {
    uint premultiplyOutput;
    uint flags;
    uint pad0;
    uint pad1;
};

[[vk::push_constant]]
ConstantBuffer<VfxRibbonPush> push;

[[vk::binding(1, 0)]]
Sampler2D<float4> spriteTexture;

struct VertexInput {
    [[vk::location(0)]] float4 positionSoftFade;
    [[vk::location(1)]] float4 rgbAlpha;
    [[vk::location(2)]] float4 uvPad;
};

struct Varying {
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    float4 rgbAlpha : TEXCOORD1;
};

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    float4 worldPos = float4(input.positionSoftFade.xyz, 1.0);
    output.position = mul(camera.projection, mul(camera.view, worldPos));
    output.uv = input.uvPad.xy;
    output.rgbAlpha = input.rgbAlpha;
    return output;
}

[shader("fragment")]
float4 fragmentMain(Varying input) : SV_Target {
    float4 texSample = spriteTexture.Sample(input.uv);
    // Smooth cross-width edge feather (v in [0, 1] -> peak at 0.5, soft edges at 0 and 1).
    float edgeV = abs(input.uv.y * 2.0 - 1.0);
    float crossFade = saturate(1.0 - edgeV * edgeV);
    float3 rgb = input.rgbAlpha.rgb * texSample.rgb;
    float alpha = saturate(input.rgbAlpha.a * texSample.a * crossFade);
    if (alpha <= 1e-4) {
        discard;
    }
    if (push.premultiplyOutput != 0u) {
        return float4(rgb * alpha, alpha);
    }
    return float4(rgb * crossFade, alpha);
}

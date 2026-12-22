// Spec 0285 R3-R4 / ADR 0322 D3-D4: CPU-tessellated camera-facing VFX Ribbon / Trail with linear depth soft fade.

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

[[vk::binding(2, 0)]]
Sampler2D<float> depthImage;

struct VertexInput {
    [[vk::location(0)]] float4 positionSoftFade;
    [[vk::location(1)]] float4 rgbAlpha;
    [[vk::location(2)]] float4 uvPad;
};

struct Varying {
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    float4 rgbAlpha : TEXCOORD1;
    float softFadeMeters : TEXCOORD2;
};

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    float4 worldPos = float4(input.positionSoftFade.xyz, 1.0);
    output.position = mul(camera.projection, mul(camera.view, worldPos));
    output.uv = input.uvPad.xy;
    output.rgbAlpha = input.rgbAlpha;
    output.softFadeMeters = input.positionSoftFade.w;
    return output;
}

float linearViewDistance(float ndcZ) {
    if (abs(camera.projection[3][3]) > 0.5) {
        return -(ndcZ - camera.projection[2][3]) / camera.projection[2][2];
    }
    return camera.projection[2][3] / (ndcZ + camera.projection[2][2]);
}

[shader("fragment")]
float4 fragmentMain(Varying input, float4 fragCoord : SV_Position) : SV_Target {
    int3 pixelAddr = int3(int2(fragCoord.xy), 0);
    float sceneDepth = depthImage.Load(pixelAddr);
    if (fragCoord.z >= sceneDepth) {
        discard;
    }

    float softFade = 1.0;
    if (input.softFadeMeters > 1e-4 && sceneDepth < 0.999999) {
        float sceneViewZ = linearViewDistance(sceneDepth);
        float ribbonViewZ = linearViewDistance(fragCoord.z);
        softFade = saturate((sceneViewZ - ribbonViewZ) / input.softFadeMeters);
    }

    float4 texSample = spriteTexture.Sample(input.uv);
    float edgeV = abs(input.uv.y * 2.0 - 1.0);
    float crossFade = saturate(1.0 - edgeV * edgeV);
    float3 rgb = input.rgbAlpha.rgb * texSample.rgb;
    float alpha = saturate(input.rgbAlpha.a * texSample.a * crossFade * softFade);
    if (alpha <= 1e-4) {
        discard;
    }
    if (push.premultiplyOutput != 0u) {
        return float4(rgb * alpha, alpha);
    }
    return float4(rgb * crossFade * softFade, alpha);
}

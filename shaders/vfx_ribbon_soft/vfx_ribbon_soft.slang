// Spec 0288 R3-R4 / Spec 0289 R2 / ADR 0325-0326: CPU-tessellated camera-facing VFX Ribbon / Trail
// with linear depth soft fade, optional directional + SH scene lighting, and exponential height fog.

#include "../deferred_opaque_probe/camera.slang"
#include "../deferred_opaque_probe/diffuse_lighting.slang"
#include "../vfx_common/vfx_lighting.slang"

struct VfxRibbonPush {
    uint premultiplyOutput;
    uint flags;
    uint pad0;
    uint pad1;
    float lightingInfluence;
    float fogInfluence;
    float pad2;
    float pad3;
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
    float3 worldPos : TEXCOORD3;
};

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    float3 wp = input.positionSoftFade.xyz;
    output.position = mul(camera.projection, mul(camera.view, float4(wp, 1.0)));
    output.uv = input.uvPad.xy;
    output.rgbAlpha = input.rgbAlpha;
    output.softFadeMeters = input.positionSoftFade.w;
    output.worldPos = wp;
    return output;
}

float linearViewDistance(float ndcZ) {
    if (abs(camera.projection[3][3]) > 0.5) {
        return -(ndcZ - camera.projection[2][3]) / camera.projection[2][2];
    }
    return camera.projection[2][3] / (ndcZ + camera.projection[2][2]);
}

float3 ribbonNormal(float3 worldPos) {
    float3 toCam = camera.cameraWorldPosition - worldPos;
    float len = length(toCam);
    float3 viewDir = (len > 1e-4) ? (toCam / len) : float3(0.0, 0.0, 1.0);
    return normalize(float3(0.0, 0.65, 0.0) + viewDir * 0.35);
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
    rgb = applyVfxSpriteLightingAndFog(rgb, input.worldPos, ribbonNormal(input.worldPos),
                                       push.lightingInfluence, push.fogInfluence, push.premultiplyOutput);
    if (push.premultiplyOutput != 0u) {
        return float4(rgb * alpha, alpha);
    }
    return float4(rgb * crossFade * softFade, alpha);
}

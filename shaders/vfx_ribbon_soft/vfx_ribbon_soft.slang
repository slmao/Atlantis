// Spec 0288 R3-R4 / Spec 0289 R2 / ADR 0325-0326: CPU-tessellated camera-facing VFX Ribbon / Trail
// with linear depth soft fade, optional directional + SH scene lighting, and exponential height fog.

#include "../deferred_opaque_probe/camera.slang"
#include "../deferred_opaque_probe/diffuse_lighting.slang"

static const float kVfxPi = 3.14159265;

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

float3 evaluateVfxSceneLighting(float3 worldPos) {
    float3 toCam = camera.cameraWorldPosition - worldPos;
    float len = length(toCam);
    float3 viewDir = (len > 1e-4) ? (toCam / len) : float3(0.0, 0.0, 1.0);
    float3 N = normalize(float3(0.0, 0.65, 0.0) + viewDir * 0.35);

    float3 sh = max(evaluateIrradianceSH(N), float3(0.0, 0.0, 0.0)) / kVfxPi;
    float shSum = sh.r + sh.g + sh.b;
    float hemi = saturate(N.y * 0.5 + 0.5);
    float3 ambient = (shSum > 1e-4) ? sh : lerp(float3(0.08, 0.09, 0.11), float3(0.24, 0.27, 0.32), hemi);

    float3 direct = float3(0.0, 0.0, 0.0);
    uint lightCount = min(camera.directionalLightCount, 4u);
    for (uint i = 0u; i < lightCount; ++i) {
        float3 L = normalize(-camera.directionalLights[i].direction);
        float wrapNoL = saturate(dot(N, L) * 0.5 + 0.5);
        direct += (camera.directionalLights[i].color * camera.directionalLights[i].intensity) * (wrapNoL / kVfxPi);
    }
    return ambient + direct;
}

float3 applyVfxLightingAndFog(float3 rgb, float3 worldPos) {
    float li = saturate(push.lightingInfluence);
    if (li > 1e-4) {
        rgb *= lerp(float3(1.0, 1.0, 1.0), evaluateVfxSceneLighting(worldPos), li);
    }
    float fi = saturate(push.fogInfluence);
    if (fi > 1e-4 && camera.fog.density > 0.0) {
        float fog = saturate(heightFogAmount(worldPos) * fi);
        if (push.premultiplyOutput != 0u) {
            rgb = lerp(rgb, camera.fog.color, fog);
        } else {
            rgb *= (1.0 - fog);
        }
    }
    return rgb;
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
    rgb = applyVfxLightingAndFog(rgb, input.worldPos);
    if (push.premultiplyOutput != 0u) {
        return float4(rgb * alpha, alpha);
    }
    return float4(rgb * crossFade * softFade, alpha);
}

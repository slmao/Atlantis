// Spec 0288 R2-R3 / Spec 0289 R2 / ADR 0325-0326: depth-faded soft VFX sprite particles
// with optional directional + SH hemisphere scene lighting and exponential height fog.

#include "../deferred_opaque_probe/camera.slang"
#include "../deferred_opaque_probe/diffuse_lighting.slang"

static const float kVfxPi = 3.14159265;

struct VfxParticlePush {
    uint renderMode;
    uint premultiplyOutput;
    uint proceduralShape;
    uint flags;
    float lightingInfluence;
    float fogInfluence;
    float pad0;
    float pad1;
};

[[vk::push_constant]]
ConstantBuffer<VfxParticlePush> push;

[[vk::binding(1, 0)]]
Sampler2D<float4> spriteTexture;

[[vk::binding(2, 0)]]
Sampler2D<float> depthImage;

struct VertexInput {
    [[vk::location(0)]] float2 corner;
    [[vk::location(1)]] float2 quadUv;
    [[vk::location(2)]] float4 centerWidth;
    [[vk::location(3)]] float4 axisOrAngleHeight;
    [[vk::location(4)]] float4 rgbAlpha;
    [[vk::location(5)]] float4 uvRect;
    [[vk::location(6)]] float4 nextUvAndParams;
};

struct Varying {
    float4 position : SV_Position;
    float2 atlasUv0 : TEXCOORD0;
    float2 atlasUv1 : TEXCOORD1;
    float2 quadUv : TEXCOORD2;
    float4 rgbAlpha : TEXCOORD3;
    float2 blendAndSoft : TEXCOORD4;
    float3 worldPos : TEXCOORD5;
    float3 worldNormal : TEXCOORD6;
};

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    float3 center = input.centerWidth.xyz;
    float width = input.centerWidth.w;
    float height = input.axisOrAngleHeight.w;

    float3 camRight = normalize(float3(camera.view[0][0], camera.view[0][1], camera.view[0][2]));
    float3 camUp = normalize(float3(camera.view[1][0], camera.view[1][1], camera.view[1][2]));
    float3 camForward = normalize(-float3(camera.view[2][0], camera.view[2][1], camera.view[2][2]));

    float3 worldOffset;
    if (push.renderMode == 1u) {
        float3 axis = input.axisOrAngleHeight.xyz;
        float axisLen = length(axis);
        float3 dir = (axisLen > 1e-4) ? (axis / axisLen) : camRight;
        float3 toCam = camera.cameraWorldPosition - center;
        float toCamLen = length(toCam);
        float3 viewDir = (toCamLen > 1e-4) ? (toCam / toCamLen) : -camForward;
        float3 side = cross(viewDir, dir);
        float sideLen = length(side);
        if (sideLen < 1e-3) {
            float3 fallbackRef = (abs(dot(dir, camUp)) < 0.9) ? camUp : camRight;
            side = normalize(cross(fallbackRef, dir));
        } else {
            side /= sideLen;
        }
        worldOffset = dir * (input.corner.x * width) + side * (input.corner.y * height);
    } else {
        float angle = input.axisOrAngleHeight.x;
        float s = sin(angle);
        float c = cos(angle);
        float2 rotated = float2(
            input.corner.x * c - input.corner.y * s,
            input.corner.x * s + input.corner.y * c);
        worldOffset = camRight * (rotated.x * width) + camUp * (rotated.y * height);
    }

    float3 wp = center + worldOffset;
    float4 worldPos = float4(wp, 1.0);
    float3 toCamVec = camera.cameraWorldPosition - wp;
    float toCamLen2 = length(toCamVec);
    float3 viewNorm = (toCamLen2 > 1e-4) ? (toCamVec / toCamLen2) : -camForward;
    float3 puffNorm = normalize(viewNorm * 0.55 + camRight * (input.corner.x * 1.1) + camUp * (input.corner.y * 1.1) +
                                float3(0.0, 0.35, 0.0));

    output.position = mul(camera.projection, mul(camera.view, worldPos));
    output.atlasUv0 = input.uvRect.xy + input.quadUv * input.uvRect.zw;
    output.atlasUv1 = input.nextUvAndParams.xy + input.quadUv * input.uvRect.zw;
    output.quadUv = input.quadUv;
    output.rgbAlpha = input.rgbAlpha;
    output.blendAndSoft = input.nextUvAndParams.zw;
    output.worldPos = wp;
    output.worldNormal = puffNorm;
    return output;
}

float linearViewDistance(float ndcZ) {
    if (abs(camera.projection[3][3]) > 0.5) {
        return -(ndcZ - camera.projection[2][3]) / camera.projection[2][2];
    }
    return camera.projection[2][3] / (ndcZ + camera.projection[2][2]);
}

float4 evaluateProceduralShape(uint shape, float2 qUv) {
    if (shape == 0u) {
        return float4(1.0, 1.0, 1.0, 1.0);
    }

    float2 centered = qUv * 2.0 - 1.0;
    float r = length(centered);

    if (shape == 1u) {
        if (r >= 1.0) return float4(0.0, 0.0, 0.0, 0.0);
        float core = exp(-r * r * 9.0);
        float halo = pow(saturate(1.0 - r), 2.2);
        float alpha = saturate(core * 0.95 + halo * 0.72);
        float3 tint = lerp(float3(1.0, 0.78, 0.45), float3(1.35, 1.28, 1.15), saturate(core * 1.4));
        return float4(tint, alpha);
    }

    if (shape == 2u) {
        float u = saturate(qUv.x);
        float v = centered.y;
        float headFalloff = (u > 0.85) ? exp(-42.0 * (u - 0.85) * (u - 0.85)) : 1.0;
        float tailFade = saturate(u * 1.35);
        float crossCore = exp(-v * v * 8.5);
        float crossHalo = exp(-v * v * 2.4) * 0.45;
        float alpha = saturate((crossCore + crossHalo) * tailFade * headFalloff);
        float3 tint = lerp(float3(1.0, 0.55, 0.14), float3(1.3, 1.18, 0.85), saturate(u * crossCore * 1.4));
        return float4(tint, alpha);
    }

    if (r >= 1.0) return float4(0.0, 0.0, 0.0, 0.0);
    float lobe1 = saturate(1.0 - length(centered - float2(-0.22, -0.14)) * 1.32);
    float lobe2 = saturate(1.0 - length(centered - float2(0.24, -0.06)) * 1.38);
    float lobe3 = saturate(1.0 - length(centered - float2(0.04, 0.22)) * 1.35);
    float body = saturate(1.0 - r);
    float density = max(body * body * (3.0 - 2.0 * body),
                        max(lobe1 * lobe1, max(lobe2 * lobe2, lobe3 * lobe3)) * 0.88);
    float edgeFade = smoothstep(1.0, 0.62, r);
    float alpha = saturate(density * edgeFade);
    float shade = saturate(0.86 - 0.24 * centered.y + 0.14 * (lobe1 - lobe3));
    return float4(float3(shade, shade, shade), alpha);
}

float3 evaluateVfxSceneLighting(float3 worldNormal) {
    float3 N = normalize(worldNormal);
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

float3 applyVfxLightingAndFog(float3 rgb, float3 worldPos, float3 worldNormal) {
    float li = saturate(push.lightingInfluence);
    if (li > 1e-4) {
        rgb *= lerp(float3(1.0, 1.0, 1.0), evaluateVfxSceneLighting(worldNormal), li);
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
    float fadeDist = input.blendAndSoft.y;
    if (fadeDist > 1e-4 && sceneDepth < 0.999999) {
        float sceneViewZ = linearViewDistance(sceneDepth);
        float particleViewZ = linearViewDistance(fragCoord.z);
        softFade = saturate((sceneViewZ - particleViewZ) / fadeDist);
    }

    float4 texSample = spriteTexture.Sample(input.atlasUv0);
    float blendFactor = saturate(input.blendAndSoft.x);
    if (blendFactor > 1e-4) {
        float4 nextSample = spriteTexture.Sample(input.atlasUv1);
        texSample = lerp(texSample, nextSample, blendFactor);
    }
    float4 shapeSample = evaluateProceduralShape(push.proceduralShape, input.quadUv);
    float3 rgb = input.rgbAlpha.rgb * texSample.rgb * shapeSample.rgb;
    float alpha = saturate(input.rgbAlpha.a * texSample.a * shapeSample.a * softFade);
    if (alpha <= 1e-4) {
        discard;
    }
    rgb = applyVfxLightingAndFog(rgb, input.worldPos, input.worldNormal);
    if (push.premultiplyOutput != 0u) {
        return float4(rgb * alpha, alpha);
    }
    return float4(rgb * softFade, alpha);
}

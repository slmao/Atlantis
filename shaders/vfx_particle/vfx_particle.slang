// Spec 0278 R2 / ADR 0315 D3: hardware-instanced 3D VFX sprite particles.
// Expands a shared unit quad (binding 0, 16 B/vertex) from a 64 B per-instance stream (binding 1:
// center+width, axisOrAngle+height, linearHDR+alpha, uvOffset+uvScale) in Billboard or
// velocity-stretched Billboard mode, with optional procedural sprite shapes multiplied by binding 1 texture.

#include "../deferred_opaque_probe/camera.slang"

struct VfxParticlePush {
    // 0 = camera-facing Billboard (axisOrAngle.x = angle rad), 1 = velocity-stretched Billboard (axisOrAngle.xyz = axis)
    uint renderMode;
    // 1 = PremultipliedAlpha output (rgb * a, a); 0 = Additive output (rgb, a)
    uint premultiplyOutput;
    // 0 = Texture only, 1 = SoftRadialGlow, 2 = SparkStreak, 3 = SoftSmokePuff
    uint proceduralShape;
    uint flags;
};

[[vk::push_constant]]
ConstantBuffer<VfxParticlePush> push;

[[vk::binding(1, 0)]]
Sampler2D<float4> spriteTexture;

struct VertexInput {
    [[vk::location(0)]] float2 corner;
    [[vk::location(1)]] float2 quadUv;
    [[vk::location(2)]] float4 centerWidth;
    [[vk::location(3)]] float4 axisOrAngleHeight;
    [[vk::location(4)]] float4 rgbAlpha;
    [[vk::location(5)]] float4 uvRect;
};

struct Varying {
    float4 position : SV_Position;
    float2 atlasUv : TEXCOORD0;
    float2 quadUv : TEXCOORD1;
    float4 rgbAlpha : TEXCOORD2;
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
        // Velocity-stretched billboard: width along motion axis, height perpendicular to view & axis.
        float3 axis = input.axisOrAngleHeight.xyz;
        float axisLen = length(axis);
        float3 dir = (axisLen > 1e-4) ? (axis / axisLen) : camRight;
        float3 toCam = camera.cameraWorldPosition - center;
        float toCamLen = length(toCam);
        float3 viewDir = (toCamLen > 1e-4) ? (toCam / toCamLen) : -camForward;
        float3 side = cross(viewDir, dir);
        float sideLen = length(side);
        if (sideLen < 1e-3) {
            // Near-parallel view fallback avoids degeneracy and preserves stable orientation.
            float3 fallbackRef = (abs(dot(dir, camUp)) < 0.9) ? camUp : camRight;
            side = normalize(cross(fallbackRef, dir));
        } else {
            side /= sideLen;
        }
        worldOffset = dir * (input.corner.x * width) + side * (input.corner.y * height);
    } else {
        // Camera-facing billboard rotated by axisOrAngleHeight.x radians in view plane.
        float angle = input.axisOrAngleHeight.x;
        float s = sin(angle);
        float c = cos(angle);
        float2 rotated = float2(
            input.corner.x * c - input.corner.y * s,
            input.corner.x * s + input.corner.y * c);
        worldOffset = camRight * (rotated.x * width) + camUp * (rotated.y * height);
    }

    float4 worldPos = float4(center + worldOffset, 1.0);
    output.position = mul(camera.projection, mul(camera.view, worldPos));
    output.atlasUv = input.uvRect.xy + input.quadUv * input.uvRect.zw;
    output.quadUv = input.quadUv;
    output.rgbAlpha = input.rgbAlpha;
    return output;
}

float4 evaluateProceduralShape(uint shape, float2 qUv) {
    if (shape == 0u) {
        return float4(1.0, 1.0, 1.0, 1.0);
    }

    float2 centered = qUv * 2.0 - 1.0;
    float r = length(centered);

    if (shape == 1u) {
        // SoftRadialGlow: bright incandescent core + smooth exponential halo.
        if (r >= 1.0) return float4(0.0, 0.0, 0.0, 0.0);
        float core = exp(-r * r * 9.0);
        float halo = pow(saturate(1.0 - r), 2.2);
        float alpha = saturate(core * 0.95 + halo * 0.72);
        float3 tint = lerp(float3(1.0, 0.78, 0.45), float3(1.35, 1.28, 1.15), saturate(core * 1.4));
        return float4(tint, alpha);
    }

    if (shape == 2u) {
        // SparkStreak: elongated streak along +U with hot tip and smooth tapered tail.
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

    // SoftSmokePuff (shape == 3): soft multi-lobe volumetric cloud with subtle top-lit shading.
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

[shader("fragment")]
float4 fragmentMain(Varying input) : SV_Target {
    float4 texSample = spriteTexture.Sample(input.atlasUv);
    float4 shapeSample = evaluateProceduralShape(push.proceduralShape, input.quadUv);
    float3 rgb = input.rgbAlpha.rgb * texSample.rgb * shapeSample.rgb;
    float alpha = saturate(input.rgbAlpha.a * texSample.a * shapeSample.a);
    if (alpha <= 1e-4) {
        discard;
    }
    if (push.premultiplyOutput != 0u) {
        return float4(rgb * alpha, alpha);
    }
    return float4(rgb, alpha);
}

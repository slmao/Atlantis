struct VertexInput { [[vk::location(0)]] float2 position; };

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    return float4(input.position, 0.0, 1.0);
}

[[vk::binding(0, 0)]] Sampler2D<float4> opaqueHdr;
[[vk::binding(1, 0)]] Sampler2D<float> sceneDepth;

struct Constants {
    float2 inverseExtent;
    float2 depthProjection;
    float inverseFocusDistance;
    float inverseFarTransition;
    float farBlurRadius;
    float unused;
    float4 padding;
};
[[vk::push_constant]] ConstantBuffer<Constants> config;

static const int2 taps[12] = {
    int2(1, 0), int2(0, 1), int2(-1, 0), int2(0, -1),
    int2(1, 1), int2(-1, 1), int2(-1, -1), int2(1, -1),
    int2(2, 0), int2(0, 2), int2(-2, 0), int2(0, -2),
};

float viewDepth(float2 uv) {
    const float d = sceneDepth.SampleLevel(uv, 0);
    if (!isfinite(d) || d < 0.0 || d >= 1.0) return 0.0;
    const float z = config.depthProjection.y / (d + config.depthProjection.x);
    return isfinite(z) && z > 0.0 ? z : 0.0;
}

float radiusAt(float z) {
    return config.farBlurRadius * saturate((config.inverseFocusDistance - 1.0 / z) * config.inverseFarTransition);
}

[shader("fragment")]
float4 fragmentMain(float4 pixel : SV_Position) : SV_Target {
    const float2 uv = pixel.xy * config.inverseExtent;
    const float4 center = opaqueHdr.SampleLevel(uv, 0);
    const float z = viewDepth(uv);
    if (z <= 0.0) return center;
    const float radius = radiusAt(z);
    if (radius <= 0.55) return center;

    const float referencePerPixel = 343.0 * config.inverseExtent.y;
    const float stepPixels = max(1.0, floor(1.0 / referencePerPixel + 0.5));
    float3 color = center.rgb;
    float weights = 1.0;
    [unroll] for (int i = 0; i < 12; ++i) {
        const float2 offset = float2(taps[i]) * stepPixels;
        const float dist = length(offset) * referencePerPixel;
        const float spatialWeight = (i < 4 ? 0.70 : i < 8 ? 0.65 : 0.45) *
            smoothstep(dist - 0.60, dist + 0.60, radius);
        const float2 tapUv = (pixel.xy + offset) * config.inverseExtent;
        if (spatialWeight <= 0.0 || any(tapUv < 0.0) || any(tapUv >= 1.0)) continue;

        // Point depth and color refer to the same texel. Reject the foreground
        // before accessing its color, including a neighbor that lies in focus.
        const float tapZ = viewDepth(tapUv);
        if (tapZ <= 0.0) continue;
        const float nearer = max(0.0, (z - tapZ) / z);
        const float weight = spatialWeight * smoothstep(0.35, 0.75, radiusAt(tapZ) / radius) *
            (1.0 - smoothstep(0.06, 0.18, nearer));
        if (weight <= 0.0) continue;
        color += opaqueHdr.SampleLevel(tapUv, 0).rgb * weight;
        weights += weight;
    }
    return float4(lerp(center.rgb, color / weights, smoothstep(0.55, 1.8, radius)), center.a);
}

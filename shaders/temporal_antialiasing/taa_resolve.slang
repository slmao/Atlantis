struct VertexInput { [[vk::location(0)]] float2 position; };

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    return float4(input.position, 0.0, 1.0);
}

[[vk::binding(0, 0)]] Sampler2D<float4> currentColor;
[[vk::binding(1, 0)]] Sampler2D<float> currentDepth;
[[vk::binding(2, 0)]] Sampler2D<float4> previousHistory;

struct Constants {
    float4x4 previousClipFromCurrentView;
    float4 projection;
    float2 projectionOffset;
    float2 inverseExtent;
    uint4 history;
};
[[vk::push_constant]] ConstantBuffer<Constants> config;

static const float invalidDepth = -65504.0;

float3 toYCoCg(float3 c) {
    return float3((c.r + 2.0*c.g + c.b)*0.25, (c.r-c.b)*0.5, (-c.r+2.0*c.g-c.b)*0.25);
}

float3 toRgb(float3 c) {
    return float3(c.x+c.y-c.z, c.x+c.z, c.x-c.y-c.z);
}

[shader("fragment")]
float4 fragmentMain(float4 pixel : SV_Position) : SV_Target {
    float2 uv = pixel.xy * config.inverseExtent;
    float3 color = currentColor.SampleLevel(uv, 0).rgb;
    float depth = currentDepth.SampleLevel(uv, 0);
    if (depth >= 1.0) return float4(color, invalidDepth);
    // A thin foreground feature can cover a different raster sample at each phase. Use the nearest
    // depth from the local cross for reprojection, while clear-depth sky still bypasses history.
    float2 halfTexel = 0.5 * config.inverseExtent;
    [unroll] for (int axis = 0; axis < 2; ++axis) {
        float2 offset = (axis == 0 ? float2(1, 0) : float2(0, 1)) * config.inverseExtent;
        depth = min(depth, currentDepth.SampleLevel(clamp(uv - offset, halfTexel, 1.0-halfTexel), 0));
        depth = min(depth, currentDepth.SampleLevel(clamp(uv + offset, halfTexel, 1.0-halfTexel), 0));
    }
    float distance = config.projection.w / (depth + config.projection.z);
    if (!isfinite(distance) || distance <= 0.0) return float4(color, invalidDepth);
    float encodedDepth = log2(distance);
    if (config.history.x == 0) return float4(color, encodedDepth);

    // History pixels live on the unjittered grid. Project the current grid point into the jittered depth image.
    // The offset is below half a texel, so the point depth lookup still selects the current raster texel.
    float2 rasterUv = uv - 0.5 * config.projectionOffset;
    float2 ndc = rasterUv * 2.0 - 1.0;
    float3 viewPosition = float3((ndc + config.projectionOffset) * config.projection.xy, -1.0) * distance;
    float4 previous = mul(config.previousClipFromCurrentView, float4(viewPosition, 1.0));
    if (!all(isfinite(previous)) || previous.w <= 0.0 || previous.z < 0.0 || previous.z >= previous.w)
        return float4(color, encodedDepth);
    float2 historyUv = (previous.xy / previous.w) * 0.5 + 0.5;
    if (any(historyUv < halfTexel) || any(historyUv > 1.0 - halfTexel)) return float4(color, encodedDepth);
    float2 nearestUv = (floor(historyUv / config.inverseExtent) + 0.5) * config.inverseExtent;
    float historyDepth = previousHistory.SampleLevel(nearestUv, 0).a;
    float expectedDepth = log2(previous.w);
    float motion = length((historyUv - uv) / config.inverseExtent);
    const bool differentDepth = abs(historyDepth - expectedDepth) > 0.032 + 0.001*abs(expectedDepth);
    if (!isfinite(historyDepth) || historyDepth == invalidDepth || (differentDepth && motion > 0.8))
        return float4(color, encodedDepth);

    float3 center = toYCoCg(color);
    float3 minimum = center;
    float3 maximum = center;
    float3 neighborhood = 0.0;
    [unroll] for (int y = -1; y <= 1; ++y) {
        [unroll] for (int x = -1; x <= 1; ++x) {
            float2 tap = clamp(uv + float2(x,y) * config.inverseExtent, halfTexel, 1.0-halfTexel);
            float3 neighbor = toYCoCg(currentColor.SampleLevel(tap, 0).rgb);
            neighborhood += neighbor;
            minimum = min(minimum, neighbor);
            maximum = max(maximum, neighbor);
        }
    }
    float3 history = toYCoCg(previousHistory.SampleLevel(historyUv, 0).rgb);
    if (!all(isfinite(history))) return float4(color, encodedDepth);
    float3 clamped = clamp(history, minimum, maximum);
    float disagreement = abs(history.x - clamped.x) / (abs(center.x) + 0.025);
    float weight = 0.865 * exp2(-0.1 * motion - 2.0 * disagreement);
    float3 resolved = lerp(center, clamped, weight);
    resolved.x = clamp(resolved.x + 0.075*(center.x - neighborhood.x / 9.0), minimum.x, maximum.x);
    return float4(max(toRgb(resolved), 0.0), encodedDepth);
}

struct VertexInput { [[vk::location(0)]] float2 position; };

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    return float4(input.position, 0.0, 1.0);
}

[[vk::binding(0, 0)]]
Sampler2D<float> cameraDepth;
#if defined(ATLANTIS_AO_RESOLVE)
[[vk::binding(1, 0)]]
Sampler2D<float4> halfVisibility;
#endif

struct Constants {
    float4 projection;
    uint2 extent;
    float2 projectionOffset;
};
[[vk::push_constant]]
ConstantBuffer<Constants> constants;

static const float radius = 0.35;
static const float bias = 0.005;

bool inBounds(int2 pixel) {
    return all(pixel >= 0) && all(pixel < int2(constants.extent));
}

float depthAt(int2 pixel) {
    float2 uv = (float2(pixel) + 0.5) / float2(constants.extent);
    return cameraDepth.SampleLevel(uv, 0);
}

float viewDistance(float depth) {
    return constants.projection.w / (depth + constants.projection.z);
}

float3 viewPosition(int2 pixel, float depth) {
    float2 ndc = 2.0 * (float2(pixel) + 0.5) / float2(constants.extent) - 1.0;
    float distance = viewDistance(depth);
    return float3((ndc + constants.projectionOffset) * constants.projection.xy, -1.0) * distance;
}

float3 deltaAt(int2 pixel, float3 center) {
    if (!inBounds(pixel)) return 0.0;
    float depth = depthAt(pixel);
    return depth < 1.0 ? viewPosition(pixel, depth) - center : 0.0;
}

float3 slope(float3 positive, float3 negative) {
    if (dot(positive, positive) == 0.0) return negative;
    if (dot(negative, negative) == 0.0) return positive;
    return abs(positive.z) < abs(negative.z) ? positive : negative;
}

float3 normalAt(int2 pixel, float3 center) {
    float3 horizontal = slope(deltaAt(pixel + int2(1, 0), center), -deltaAt(pixel - int2(1, 0), center));
    float3 vertical = slope(deltaAt(pixel + int2(0, 1), center), -deltaAt(pixel - int2(0, 1), center));
    float3 normal = cross(horizontal, vertical);
    float lengthSquared = dot(normal, normal);
    if (lengthSquared < 1e-14) return 0.0;
    return normal * rsqrt(lengthSquared) * (dot(normal, center) > 0.0 ? -1.0 : 1.0);
}

float2 signNotZero(float2 v) {
    return float2(v.x < 0.0 ? -1.0 : 1.0, v.y < 0.0 ? -1.0 : 1.0);
}

float2 encodeNormal(float3 normal) {
    normal /= abs(normal.x) + abs(normal.y) + abs(normal.z);
    float2 xy = normal.z < 0.0 ? (1.0 - abs(normal.yx)) * signNotZero(normal.xy) : normal.xy;
    return xy * 0.5 + 0.5;
}

float3 decodeNormal(float2 encoded) {
    float2 xy = encoded * 2.0 - 1.0;
    float3 normal = float3(xy, 1.0 - abs(xy.x) - abs(xy.y));
    normal.xy -= max(0.0, -normal.z) * signNotZero(normal.xy);
    return normalize(normal);
}

int2 footprintOffset(int index) {
    return int2(index % 2, index / 2);
}

#if !defined(ATLANTIS_AO_RESOLVE)
[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int2 halfPixel = int2(position.xy);
    int2 basePixel = halfPixel * 2;
    float depth = 1.0;
    int index = 0;
    [unroll] for (int i = 0; i < 4; ++i) {
        int2 candidate = basePixel + footprintOffset(i);
        if (!inBounds(candidate)) continue;
        float value = depthAt(candidate);
        if (value < depth) {
            depth = value;
            index = i;
        }
    }
    if (depth >= 1.0) return float4(1.0, 0.5, 0.5, 0.0);
    int2 pixel = basePixel + footprintOffset(index);
    float3 center = viewPosition(pixel, depth);
    float3 normal = normalAt(pixel, center);
    if (dot(normal, normal) < 0.5) return float4(1.0, 0.5, 0.5, 0.0);
    float2 screenRadius = radius * 0.5 * float2(constants.extent) / (abs(constants.projection.xy) * -center.z);
    // Rotate a fixed 2x2 pattern. The image stays stable across captures without temporal history.
    int rotation = (halfPixel.x & 1) + 2 * (halfPixel.y & 1);
    const float2 axes[8] = {
        float2(1.0, 0.0), float2(0.7071, 0.7071), float2(0.0, 1.0), float2(-0.7071, 0.7071),
        float2(0.9239, 0.3827), float2(0.3827, 0.9239), float2(-0.3827, 0.9239), float2(-0.9239, 0.3827)
    };
    const float distances[3] = {0.12, 0.40, 0.80};
    float occlusion = 0.0;
    [unroll] for (int side = 0; side < 8; ++side) {
        float direction = side < 4 ? 1.0 : -1.0;
        float2 axis = axes[(side % 4) + (rotation == 1 || rotation == 2 ? 4 : 0)] * direction;
        float horizon = 0.0;
        [unroll] for (int tap = 0; tap < 3; ++tap) {
            int2 otherPixel = pixel + int2(round(axis * screenRadius * distances[tap]));
            if (!inBounds(otherPixel) || all(otherPixel == pixel)) continue;
            float otherDepth = depthAt(otherPixel);
            if (otherDepth >= 1.0) continue;
            float3 delta = viewPosition(otherPixel, otherDepth) - center;
            float distance = length(delta);
            float elevation = saturate((dot(normal, delta) - bias) / max(distance, bias));
            horizon = max(horizon, elevation * saturate(1.0 - distance / radius));
        }
        occlusion += horizon;
    }
    // G/B cache the reconstructed normal. A stores the exact representative depth pixel offset.
    return float4(saturate(1.0 - occlusion * 0.25), encodeNormal(normal), float(index + 1) / 4.0);
}
#else
[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int2 pixel = int2(position.xy);
    float depth = depthAt(pixel);
    if (depth >= 1.0) return 1.0;
    float3 center = viewPosition(pixel, depth);
    float3 normal = normalAt(pixel, center);
    if (dot(normal, normal) < 0.5) return 1.0;
    int2 halfExtent = int2((constants.extent + 1) / 2);
    int2 basePixel = pixel / 2;
    float total = 0.0;
    float weights = 0.0;
    [unroll] for (int y = -1; y <= 1; ++y) {
        [unroll] for (int x = -1; x <= 1; ++x) {
            int2 halfPixel = basePixel + int2(x, y);
            if (any(halfPixel < 0) || any(halfPixel >= halfExtent)) continue;
            float4 entry = halfVisibility.SampleLevel((float2(halfPixel) + 0.5) / float2(halfExtent), 0);
            if (entry.a == 0.0) continue;
            int2 samplePixel = halfPixel * 2 + footprintOffset(int(round(entry.a * 4.0)) - 1);
            float3 samplePosition = viewPosition(samplePixel, depthAt(samplePixel));
            float3 delta = samplePosition - center;
            float thickness = abs(dot(normal, delta));
            float tolerance = min(radius * 0.20, max(0.012, -center.z * 0.004));
            float depthWeight = saturate(1.0 - thickness / tolerance);
            float normalWeight = saturate((dot(normal, decodeNormal(entry.gb)) - 0.65) / 0.35);
            float2 offset = float2(samplePixel - pixel);
            float weight = depthWeight * normalWeight / (1.0 + dot(offset, offset));
            total += entry.r * weight;
            weights += weight;
        }
    }
    return float4(weights > 0.0 ? total / weights : 1.0, 0.0, 0.0, 1.0);
}
#endif

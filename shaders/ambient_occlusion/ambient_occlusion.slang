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

static const float kPi = 3.14159265359;
static const float kHalfPi = 1.57079632679;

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
    normal /= max(abs(normal.x) + abs(normal.y) + abs(normal.z), 1e-6);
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

float ign(float2 p) {
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
}

float gtaoIntegrateArc(float h1, float h2, float gamma) {
    float cosGamma = cos(gamma);
    float sinGamma = sin(gamma);
    float a = -cos(2.0 * h1 - gamma) + cosGamma + 2.0 * h1 * sinGamma;
    float b = -cos(2.0 * h2 - gamma) + cosGamma + 2.0 * h2 * sinGamma;
    return 0.25 * (a + b);
}

// Tangent-plane-referenced GTAO over 4 IGN-jittered slices (ADR 0255 D1).
float evalGtaoRadius(int2 pixel, float3 center, float3 normal, float3 V,
                     float worldRadius, float maxScreenPx, int stepsPerSide,
                     float angleJitter, float stepJitter) {
    float2 pxPerMeter = 0.5 * float2(constants.extent) / (abs(constants.projection.xy) * max(-center.z, 0.05));
    float2 screenR = min(worldRadius * pxPerMeter, float2(maxScreenPx, maxScreenPx));
    if (min(screenR.x, screenR.y) < 1.5) return 1.0;

    float visSum = 0.0;
    const int kSlices = 4;
    float falloffSpan = max(worldRadius * 0.55, 0.01);

    [unroll]
    for (int s = 0; s < kSlices; ++s) {
        float phi = (float(s) + angleJitter) * (kPi / float(kSlices));
        float2 omega = float2(cos(phi), sin(phi));
        float3 dirVec = normalize(float3(omega.x * sign(constants.projection.x),
                                         omega.y * sign(constants.projection.y), 0.0));
        float3 orthoDir = dirVec - V * dot(dirVec, V);
        float orthoLen = length(orthoDir);
        if (orthoLen < 1e-5) {
            visSum += 1.0;
            continue;
        }
        orthoDir /= orthoLen;
        float3 sliceNormal = normalize(cross(orthoDir, V));
        float3 projNormal = normal - sliceNormal * dot(normal, sliceNormal);
        float projLen = length(projNormal);
        if (projLen < 1e-5) {
            visSum += 1.0;
            continue;
        }
        float cosGamma = clamp(dot(projNormal, V) / projLen, -1.0, 1.0);
        float gammaSign = dot(projNormal, orthoDir) >= 0.0 ? 1.0 : -1.0;
        float gamma = gammaSign * acos(cosGamma);
        float sinGamma = sin(gamma);

        float cosTanPos = -sinGamma;
        float cosTanNeg =  sinGamma;
        float cosH1 = cosTanPos;
        float cosH2 = cosTanNeg;

        for (int side = 0; side < 2; ++side) {
            float sgn = side == 0 ? 1.0 : -1.0;
            float cosTan = side == 0 ? cosTanPos : cosTanNeg;
            float maxCos = cosTan;
            [loop]
            for (int t = 1; t <= stepsPerSide; ++t) {
                float u = (float(t) - 0.5 + 0.5 * stepJitter) / float(stepsPerSide);
                float2 off = omega * sgn * screenR * (u * u);
                if (dot(off, off) < 1.0) off = omega * sgn * 1.25;
                int2 q = pixel + int2(round(off));
                if (!inBounds(q) || all(q == pixel)) continue;
                float qd = depthAt(q);
                if (qd >= 1.0) continue;
                float3 delta = viewPosition(q, qd) - center;
                float dist2 = dot(delta, delta);
                if (dist2 < 1e-6) continue;
                float dist = sqrt(dist2);
                if (dist >= worldRadius) {
                    maxCos = lerp(maxCos, cosTan, 0.08);
                    continue;
                }
                float cosHorizon = dot(delta, V) / dist;
                float w = saturate((worldRadius - dist) / falloffSpan);
                float fgJump = saturate((delta.z - worldRadius * 0.35) / (worldRadius * 0.65));
                w *= (1.0 - 0.55 * fgJump);
                float weighted = lerp(cosTan, max(cosHorizon, cosTan), w);
                if (weighted > maxCos) {
                    maxCos = weighted;
                } else {
                    maxCos = lerp(maxCos, weighted, 0.05);
                }
            }
            if (side == 0) cosH1 = maxCos;
            else cosH2 = maxCos;
        }

        float h1 = clamp(-acos(clamp(cosH2, -1.0, 1.0)), gamma - kHalfPi, gamma + kHalfPi);
        float h2 = clamp( acos(clamp(cosH1, -1.0, 1.0)), gamma - kHalfPi, gamma + kHalfPi);
        visSum += projLen * gtaoIntegrateArc(h1, h2, gamma);
    }

    return saturate(visSum / float(kSlices));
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
    float3 V = normalize(-center);
    // Static spatial IGN keeps cold captures deterministic without temporal history.
    float j1 = ign(float2(halfPixel));
    float j2 = ign(float2(halfPixel) + float2(17.0, 31.0));

    float visNear = evalGtaoRadius(pixel, center, normal, V, 0.55, 64.0, 4, j1, j2);
    float visFar = evalGtaoRadius(pixel, center, normal, V, 2.5, 220.0, 6, frac(j1 + 0.5), frac(j2 + 0.5));
    // G/B cache the geometric normal; A stores the representative depth pixel offset.
    return float4(min(visNear, visFar), encodeNormal(normal), float(index + 1) / 4.0);
}
#else
[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int2 pixel = int2(position.xy);
    float depth = depthAt(pixel);
    if (depth >= 1.0) return float4(1.0, 0.0, 0.0, 1.0);
    float3 center = viewPosition(pixel, depth);
    float3 normal = normalAt(pixel, center);
    if (dot(normal, normal) < 0.5) return float4(1.0, 0.0, 0.0, 1.0);
    int2 halfExtent = int2((constants.extent + 1) / 2);
    int2 basePixel = pixel / 2;
    float total = 0.0;
    float weights = 0.0;
    [unroll] for (int y = -2; y <= 2; ++y) {
        [unroll] for (int x = -2; x <= 2; ++x) {
            int2 halfPixel = basePixel + int2(x, y);
            if (any(halfPixel < 0) || any(halfPixel >= halfExtent)) continue;
            float4 entry = halfVisibility.SampleLevel((float2(halfPixel) + 0.5) / float2(halfExtent), 0);
            if (entry.a == 0.0) continue;
            int2 samplePixel = halfPixel * 2 + footprintOffset(int(round(entry.a * 4.0)) - 1);
            float sampleDepth = depthAt(samplePixel);
            if (sampleDepth >= 1.0) continue;
            float3 samplePosition = viewPosition(samplePixel, sampleDepth);
            float3 delta = samplePosition - center;
            float thickness = abs(dot(normal, delta));
            float tolerance = min(0.08, max(0.012, -center.z * 0.005));
            float depthWeight = saturate(1.0 - thickness / tolerance);
            float zDiff = abs(samplePosition.z - center.z) / max(-center.z, 0.1);
            depthWeight *= saturate(1.0 - zDiff / 0.06);
            float normalWeight = saturate((dot(normal, decodeNormal(entry.gb)) - 0.65) / 0.35);
            float2 offset = float2(samplePixel - pixel);
            float weight = depthWeight * normalWeight / (1.0 + 0.25 * dot(offset, offset));
            total += entry.r * weight;
            weights += weight;
        }
    }
    return float4(weights > 1e-5 ? saturate(total / weights) : 1.0, 0.0, 0.0, 1.0);
}
#endif

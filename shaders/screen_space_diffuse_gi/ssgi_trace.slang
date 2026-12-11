#include "ssgi_common.slang"

#ifdef ATLANTIS_DEFERRED_SSGI
#include "ssgi_deferred_inputs.slang"
#else
[[vk::binding(0, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(1, 0)]] Sampler2D<float4> sceneColor;
[[vk::binding(2, 0)]] Sampler2D<float4> diffuseRecord;
#endif

float depthAt(int2 pixel) {
    return sceneDepth.Load(int3(pixel, 0));
}

float3 deltaAt(int2 pixel, float3 center) {
    if (!inExtent(pixel, settings.extent)) return 0.0;
    float d = depthAt(pixel);
    return d < 1.0 ? viewPosition(pixel, viewDepth(d)) - center : 0.0;
}

float3 normalAt(int2 pixel, float3 center) {
    return facingNormal(center,
        nearerSlope(deltaAt(pixel + int2(1, 0), center), -deltaAt(pixel - int2(1, 0), center)),
        nearerSlope(deltaAt(pixel + int2(0, 1), center), -deltaAt(pixel - int2(0, 1), center)));
}

float edgeConfidence(float2 uv) {
    float2 margin = min(uv, 1.0 - uv);
    return smoothstep(0.005, 0.065, min(margin.x, margin.y));
}

// One first-hit ray against the current camera's surface. An ineligible
// foreground surface still stops traversal to avoid lighting through it.
float4 traceRay(int2 receiver, float3 center, float3 surfaceNormal, float3 direction) {
    const float maxDistance = 1.5;
    float thickness = min(0.12, 0.028 + 0.015 * -center.z);
    float3 origin = center + surfaceNormal * 0.017;
    float previousGap = -1.0;
    int2 lastPixel = receiver;
    [loop]
    for (int step = 1; step <= 12; ++step) {
        float t = float(step) / 12.0;
        float distance = lerp(0.035, maxDistance, t * t);
        float3 samplePosition = origin + direction * distance;
        if (samplePosition.z >= -0.002) break;
        float2 uv = projectToUv(samplePosition);
        if (any(uv <= 0.0) || any(uv >= 1.0)) break;
        int2 pixel = int2(uv * float2(settings.extent));
        if (all(pixel == lastPixel)) continue;
        lastPixel = pixel;
        float d = depthAt(pixel);
        if (d >= 1.0) {
            previousGap = -1.0;
            continue;
        }
        float linearDepth = viewDepth(d);
        float gap = -samplePosition.z - linearDepth;
        if (gap < 0.0) {
            previousGap = gap;
            continue;
        }
        if (gap > thickness || previousGap >= 0.0) break;
#ifdef ATLANTIS_DEFERRED_SSGI
        if (!deferredDonor(pixel, linearDepth)) break;
#else
        if (diffuseRecord.Load(int3(pixel, 0)).a <= 0.0) break;
#endif
        float3 donor = viewPosition(pixel, linearDepth);
        float3 separation = donor - center;
        float hitDistance = length(separation);
        if (hitDistance < 0.065 || hitDistance > maxDistance) break;
        float3 incoming = separation / hitDistance;
        float receiverFacing = dot(incoming, surfaceNormal);
        float donorFacing = dot(-incoming, normalAt(pixel, donor));
        if (receiverFacing <= 0.09 || donorFacing <= 0.09) break;
        float3 color = max(sceneColor.Load(int3(pixel, 0)).rgb, 0.0);
        if (!all(isfinite(color))) break;
        color *= min(1.0, 3.0 / max(luminance(color), 0.001));
        float weight = edgeConfidence(uv) * saturate(receiverFacing * 1.5) *
            saturate(donorFacing * 2.0) * (1.0 - smoothstep(0.25, maxDistance, hitDistance));
        return float4(color * weight, weight);
    }
    return 0.0;
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int2 pixel = min(int2(position.xy) * 2 + 1, int2(settings.extent) - 1);
#ifdef ATLANTIS_DEFERRED_SSGI
    if (deferredReceiverDepth(pixel) == 0.0) return 0.0;
#else
    if (diffuseRecord.Load(int3(pixel, 0)).a == 0.0) return 0.0;
#endif
    float d = depthAt(pixel);
    if (d >= 1.0) return 0.0;
    float distance = viewDepth(d);
    if (!isfinite(distance) || distance <= 0.0) return 0.0;
    float3 center = viewPosition(pixel, distance);
    float3 n = normalAt(pixel, center);
    if (dot(n, n) < 0.5) return 0.0;
    float3 tangent = normalize(cross(abs(n.y) < 0.95 ? float3(0, 1, 0) : float3(0, 0, 1), n));
    float3 bitangent = cross(n, tangent);
    // Stratify azimuth over neighbouring half-resolution pixels. The bilateral
    // reconstruction gathers different directions without rotating them over time.
    int2 halfPixel = int2(position.xy);
    int phase = (halfPixel.x & 1) + 2 * (halfPixel.y & 1);
    float angle = (float(phase) + 0.5) * pi / 8.0;
    float3 axis = cos(angle) * tangent + sin(angle) * bitangent;
    float3 perpendicular = cross(n, axis);
    // On upright receivers, use two directions grazing toward adjacent ground.
    // Bias gently toward the visible side of the tangent plane, which avoids
    // spending both of those rays behind the camera-facing silhouette.
    float3 down = settings.viewDown.xyz - n * dot(settings.viewDown.xyz, n);
    float3 nearRay = normalize(n * 0.38 + axis);
    float3 farRay = normalize(n * 0.57 + perpendicular);
    if (dot(down, down) > 0.55) {
        down = normalize(down);
        float3 across = cross(n, down);
        float towardViewer = clamp(3.5 * dot(across, normalize(-center)), -1.0, 1.0);
        float3 floorDirection = normalize(down + across * towardViewer * 0.27);
        nearRay = normalize(n * 0.23 + floorDirection);
        farRay = normalize(n * 0.56 + normalize(down + across * towardViewer * 0.43));
    }
    float4 sum = 0.0;
    sum += traceRay(pixel, center, n, nearRay);
    sum += traceRay(pixel, center, n, normalize(n * 0.88 - axis));
    sum += traceRay(pixel, center, n, farRay);
    sum += traceRay(pixel, center, n, normalize(n * 0.94 - perpendicular));
    if (sum.a <= 0.0) return 0.0;
    float2 uv = (float2(pixel) + 0.5) / float2(settings.extent);
    return float4(pi * sum.rgb / sum.a, min(0.5, sum.a * 0.48) * edgeConfidence(uv));
}

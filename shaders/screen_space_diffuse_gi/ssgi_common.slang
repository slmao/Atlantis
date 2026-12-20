struct VertexInput { [[vk::location(0)]] float2 position; };

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    return float4(input.position, 0.0, 1.0);
}

#ifdef ATLANTIS_DEFERRED_SSGI
struct Constants {
    float4 projection;
    uint2 extent;
    float2 projectionOffset;
    float4x4 previousClipFromCurrentView;
    float exposureScale;
    uint frameIndex;
    uint historyValid;
    uint colorHistoryValid;
};
#else
struct Constants {
    float4 projection;
    uint2 extent;
    float2 projectionOffset;
    float4 viewDown;
};
#endif

[[vk::push_constant]] ConstantBuffer<Constants> settings;

static const float pi = 3.14159265359;

bool inExtent(int2 pixel, uint2 extent) {
    return all(pixel >= 0) && all(pixel < int2(extent));
}

float viewDepth(float hardwareDepth) {
    return settings.projection.w / (hardwareDepth + settings.projection.z);
}

float3 viewPosition(int2 pixel, float distance) {
    float2 ndc = 2.0 * (float2(pixel) + 0.5) / float2(settings.extent) - 1.0;
    return float3((ndc + settings.projectionOffset) * settings.projection.xy, -1.0) * distance;
}

float2 projectToUv(float3 point) {
    float2 ndc = point.xy / (-point.z * settings.projection.xy) - settings.projectionOffset;
    return ndc * 0.5 + 0.5;
}

float3 nearerSlope(float3 a, float3 b) {
    if (dot(a, a) == 0.0) return b;
    if (dot(b, b) == 0.0) return a;
    return abs(a.z) < abs(b.z) ? a : b;
}

float3 facingNormal(float3 position, float3 dx, float3 dy) {
    float3 n = cross(dx, dy);
    float squared = dot(n, n);
    return squared < 1e-14 ? float3(0.0) : n * rsqrt(squared) * (dot(n, position) > 0.0 ? -1.0 : 1.0);
}

float luminance(float3 color) {
    return dot(color, float3(0.2126, 0.7152, 0.0722));
}

// Exposure-normalized HSV Value clamp preserving chromaticity (matches HDRP SSGI_CLAMP_VALUE = 7.0).
float3 clampRadianceHsv(float3 color, float maxVal) {
    float3 c = max(color, float3(0.0));
    float v = max(c.r, max(c.g, c.b));
    if (v > maxVal && v > 1e-6) {
        c *= maxVal / v;
    }
    return c;
}

// Spec 0336 / ADR 0370: Pre-resolve Deferred mesh-to-terrain base blending pass.
// Writes in-place into records[0] via AttachmentLoad::Load + AlphaBlend (0 B extra RT).

#include "camera.slang"
#include "records.slang"

struct TerrainBaseBlendPush {
    float4x4 inverseRelativeProjection;
    float2 inverseExtent;
    float heightMinY;
    float heightMaxY;
    // x=minX, y=minZ, z=maxX, w=maxZ
    float4 boundsMinMaxXZ;
    // x=blendHeightMeters, y=blendStrength, z=noiseScale, w=contactDarkening
    float4 blendParams;
};
[[vk::push_constant]] ConstantBuffer<TerrainBaseBlendPush> blend;

[[vk::binding(1, 0)]] Sampler2D<float> depthImage;
[[vk::binding(2, 0)]] Sampler2D<float4> payloadImage;
[[vk::binding(3, 0)]] Sampler2D<float4> shadingImage;
[[vk::binding(4, 0)]] Sampler2D<float4> terrainHeightMap;
[[vk::binding(5, 0)]] Sampler2D<float4> terrainAlbedoMap;

float baseBlendHash21(float2 p) {
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float baseBlendNoise(float2 p) {
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    return lerp(lerp(baseBlendHash21(i), baseBlendHash21(i + float2(1.0, 0.0)), u.x),
                lerp(baseBlendHash21(i + float2(0.0, 1.0)), baseBlendHash21(i + float2(1.0, 1.0)), u.x), u.y);
}

// Manual 4-tap bilinear decode of 16-bit RG height avoids carry-wrap sawtooth from hardware filtering.
float2 sampleTerrainHeightAndMask(float2 uv) {
    uint w = 1u;
    uint h = 1u;
    terrainHeightMap.GetDimensions(w, h);
    float2 texel = uv * float2(w, h) - 0.5;
    int2 p0 = int2(floor(texel));
    float2 f = frac(texel);
    int2 maxP = int2(int(w) - 1, int(h) - 1);
    int2 c00 = clamp(p0, int2(0, 0), maxP);
    int2 c10 = clamp(p0 + int2(1, 0), int2(0, 0), maxP);
    int2 c01 = clamp(p0 + int2(0, 1), int2(0, 0), maxP);
    int2 c11 = clamp(p0 + int2(1, 1), int2(0, 0), maxP);

    float4 s00 = terrainHeightMap.Load(int3(c00, 0));
    float4 s10 = terrainHeightMap.Load(int3(c10, 0));
    float4 s01 = terrainHeightMap.Load(int3(c01, 0));
    float4 s11 = terrainHeightMap.Load(int3(c11, 0));

    float h00 = (s00.r * 65280.0 + s00.g * 255.0) / 65535.0;
    float h10 = (s10.r * 65280.0 + s10.g * 255.0) / 65535.0;
    float h01 = (s01.r * 65280.0 + s01.g * 255.0) / 65535.0;
    float h11 = (s11.r * 65280.0 + s11.g * 255.0) / 65535.0;

    float hNorm = lerp(lerp(h00, h10, f.x), lerp(h01, h11, f.x), f.y);
    float mask = lerp(lerp(s00.a, s10.a, f.x), lerp(s01.a, s11.a, f.x), f.y);
    return float2(hNorm, mask);
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int3 address = int3(int2(position.xy), 0);
    float4 payload = payloadImage.Load(address);
    float baseClass = baseDeferredMaterialClass(payload.a);
    // Skip sky (0), unlit (3), foliage (5..7), and terrain pixels (bit 3 set).
    if (payload.a == 0.0 || isDeferredTerrainClass(payload.a) || isDeferredFoliageClass(payload.a) || baseClass == 3.0) {
        discard;
    }

    float depth = depthImage.Load(address);
    if (depth >= 0.999999) {
        discard;
    }
    float2 ndc = position.xy * blend.inverseExtent * 2.0 - 1.0;
    float viewDistance = camera.projection[2][3] / (depth + camera.projection[2][2]);
    float3 relativePosition = mul(blend.inverseRelativeProjection, float4(ndc, 0.0, 1.0)).xyz * viewDistance;
    float3 worldPosition = camera.cameraWorldPosition + relativePosition;

    float2 span = max(blend.boundsMinMaxXZ.zw - blend.boundsMinMaxXZ.xy, float2(1e-4, 1e-4));
    float2 uv = (worldPosition.xz - blend.boundsMinMaxXZ.xy) / span;
    if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0) {
        discard;
    }

    float2 hm = sampleTerrainHeightAndMask(uv);
    if (hm.y <= 1e-3) {
        discard;
    }
    float terrainY = lerp(blend.heightMinY, blend.heightMaxY, hm.x);
    float dh = worldPosition.y - terrainY;
    float blendHeight = max(blend.blendParams.x, 0.02);
    if (dh < -0.25 || dh > blendHeight * 1.45) {
        discard;
    }

    float3 normal = decodeOctahedralNormal(shadingImage.Load(address).xy);
    float upMask = smoothstep(-0.30, 0.15, normal.y);
    if (upMask <= 1e-3) {
        discard;
    }

    float nScale = max(blend.blendParams.z, 0.0);
    float organic = 0.5;
    if (nScale > 1e-4) {
        float n0 = baseBlendNoise(worldPosition.xz * nScale);
        float n1 = baseBlendNoise(worldPosition.xz * (nScale * 2.35) + float2(17.1, 5.7));
        organic = n0 * 0.65 + n1 * 0.35;
    }
    float effectiveHeight = max(blendHeight * (0.55 + 0.85 * organic), 0.02);
    float heightMask = (1.0 - smoothstep(0.0, effectiveHeight, max(dh, 0.0))) * smoothstep(-0.25, -0.02, dh);
    float alpha = saturate(heightMask * hm.y * upMask * clamp(blend.blendParams.y, 0.0, 1.0));
    if (alpha <= 1e-3) {
        discard;
    }

    float3 terrainAlbedo = terrainAlbedoMap.SampleLevel(uv, 0.0).rgb;
    float darkening = clamp(blend.blendParams.w, 0.0, 0.85);
    float grime = lerp(1.0, 1.0 - darkening, saturate(heightMask * (0.75 + 0.5 * organic)));
    return float4(terrainAlbedo * grime, alpha);
}

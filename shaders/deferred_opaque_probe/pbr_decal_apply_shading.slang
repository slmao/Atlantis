// Spec 0352 / ADR 0386: Merges DBuffer 3D world normals & roughness/metallic into G-Buffer records[1].
// Untouched pixels pass through verbatim without octahedral re-encoding drift.

#include "records.slang"

[[vk::binding(0, 0)]] Sampler2D<float4> shadingImage;
[[vk::binding(1, 0)]] Sampler2D<float4> dbufNormal;
[[vk::binding(2, 0)]] Sampler2D<float4> dbufRma;

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int3 addr = int3(int2(position.xy), 0);
    float4 s = shadingImage.Load(addr);
    float4 dn = dbufNormal.Load(addr);
    float4 dr = dbufRma.Load(addr);

    if (dn.a <= 1e-4 && dr.a <= 1e-4) {
        return s;
    }

    float2 encNormal = s.xy;
    if (dn.a > 1e-4) {
        float3 baseN = decodeOctahedralNormal(s.xy);
        float3 blendedN = baseN * saturate(1.0 - dn.a) + dn.rgb;
        float lenSq = dot(blendedN, blendedN);
        float3 finalN = lenSq > 1e-8 ? blendedN * rsqrt(lenSq) : baseN;
        encNormal = encodeOctahedralNormal(finalN);
    }

    float roughness = (dr.a > 1e-4) ? clamp(s.z * saturate(1.0 - dr.a) + dr.r, 0.04, 1.0) : s.z;
    float metallic = (dr.a > 1e-4) ? saturate(s.w * saturate(1.0 - dr.a) + dr.g) : s.w;
    return float4(encNormal, roughness, metallic);
}

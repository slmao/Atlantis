// The producer is scene-linear HDR. Negative clear color is outside the
// radiance range and identifies a ray with no opaque/Mask hit.
[[vk::binding(ATLANTIS_LOCAL_SHADOW_BINDING, 0)]]
Sampler2D planarSampler;

float3 planarReflection(float2 pixel, float3 fallback) {
    float2 uv = pixel * camera.planarScreenToUv.xy + camera.planarScreenToUv.zw;
    if (any(uv < 0.0) || any(uv > 1.0)) return fallback;
    float3 radiance = planarSampler.SampleLevel(uv, 0.0).rgb;
    return all(radiance >= 0.0) ? radiance : fallback;
}

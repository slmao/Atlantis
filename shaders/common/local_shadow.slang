// Direction order and orientation match the Renderer atlas producer.
[[vk::binding(ATLANTIS_LOCAL_SHADOW_BINDING, 0)]]
Sampler2D<float> pointShadowAtlas;

float pointShadowVisibility(uint slot, uint lightIndex, float3 lightToReceiver, float range, float normalDotLight) {
    if (slot != lightIndex + 1 || range < 0.001) return 1.0;

    float3 axis = abs(lightToReceiver);
    float3 v = lightToReceiver;
    float forward;
    float2 facePosition;
    uint face;
    if (axis.x >= axis.y && axis.x >= axis.z) {
        face = v.x >= 0 ? 0u : 1u;
        facePosition = float2(v.x >= 0 ? -v.z : v.z, -v.y);
        forward = axis.x;
    } else if (axis.y >= axis.z) {
        face = v.y >= 0 ? 2u : 3u;
        facePosition = float2(v.x, v.y >= 0 ? v.z : -v.z);
        forward = axis.y;
    } else {
        face = v.z >= 0 ? 4u : 5u;
        facePosition = float2(v.z >= 0 ? v.x : -v.x, -v.y);
        forward = axis.z;
    }
    float nearPlane = min(0.02, range / 64.0);
    if (forward <= nearPlane) return 1.0;

    float bias = lerp(0.010, 0.002, saturate(normalDotLight));
    float receiver = max(nearPlane, forward - bias);
    float reference = (1.0 - nearPlane / receiver) * (range / (range - nearPlane));
    float2 texel = 255.5 + (254.0 / forward) * facePosition;
    float2 weights = frac(texel);
    float2 first = floor(texel);
    float2 tileOrigin = float2(face % 3u, face / 3u) * 512.0;
    float4 visibility;
    [unroll]
    for (uint tap = 0; tap < 4; ++tap) {
        float2 offset = float2(tap % 2u, tap / 2u);
        float2 pixel = tileOrigin + clamp(first + offset, 0.0, 511.0);
        float depth = pointShadowAtlas.SampleLevel((pixel + 0.5) / float2(1536, 1024), 0.0);
        visibility[tap] = reference <= depth ? 1.0 : 0.0;
    }
    return lerp(lerp(visibility.x, visibility.y, weights.x),
                lerp(visibility.z, visibility.w, weights.x), weights.y);
}

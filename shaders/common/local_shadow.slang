// Direction order and orientation match the Renderer atlas producer.
[[vk::binding(ATLANTIS_LOCAL_SHADOW_BINDING, 0)]]
Sampler2D<float> pointShadowAtlas;

float pointShadowVisibility(uint slot, uint lightIndex, float3 lightToReceiver, float3 worldNormal,
                            float range, float normalDotLight) {
    if (slot != lightIndex + 1 || range < 0.001) return 1.0;

    float nearPlane = min(0.02, range / 64.0);
    float3 absV = abs(lightToReceiver);
    float initialForward = max(absV.x, max(absV.y, absV.z));
    if (initialForward <= nearPlane) return 1.0;

    // Offset receiver along the light-facing normal by ~1.5 shadow texels projected onto the face plane
    // so 2x2 PCF clears grazing planar surfaces across cubemap seams without heavy axial depth bias.
    float3 n = dot(worldNormal, lightToReceiver) > 0.0 ? -worldNormal : worldNormal;
    float3 absN = abs(n);
    float tangentProjection = absV.x >= absV.y && absV.x >= absV.z ? (absN.y + absN.z)
                            : absV.y >= absV.z                     ? (absN.x + absN.z)
                                                                   : (absN.x + absN.y);
    float normalOffset = min((initialForward / 254.0) * (1.5 * tangentProjection), initialForward * 0.15);
    float3 v = lightToReceiver + n * normalOffset;

    float3 axis = abs(v);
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
    if (forward <= nearPlane) return 1.0;

    float texelWorld = forward / 254.0;
    float bias = max(0.0025, texelWorld * lerp(0.75, 0.35, saturate(normalDotLight)));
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

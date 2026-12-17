static const float kShadowBias = 0.0015;

float directionalVisibilityTap(float2 uv, float receiverDepth) {
    return receiverDepth <= shadowMapSampler.SampleLevel(uv, 0.0).r ? 1.0 : 0.0;
}

float computeShadowFactor(float3 worldPosition) {
    float4 shadowClip = mul(camera.lightSpaceProjection, mul(camera.lightSpaceView, float4(worldPosition, 1.0)));
    float3 shadowNdc = shadowClip.xyz / shadowClip.w;
    float2 shadowUv = shadowNdc.xy * 0.5 + 0.5;
    bool inBounds = all(shadowUv >= float2(0.0, 0.0)) && all(shadowUv <= float2(1.0, 1.0)) &&
                     shadowNdc.z >= 0.0 && shadowNdc.z <= 1.0;
    if (!inBounds) {
        return 1.0;
    }
    float receiverDepth = shadowNdc.z - kShadowBias;
    if (camera.directionalLights[0].shadowPcf == 0.0) {
        return receiverDepth <= shadowMapSampler.Sample(shadowUv).r ? 1.0 : 0.0;
    }

    // ADR 0245: interpolate visibility at texel centers after the individual comparisons.
    const float mapSize = 1024.0;
    const float halfTexel = 0.5 / mapSize;
    float2 f = frac(shadowUv * mapSize - 0.5);
    float v00 = directionalVisibilityTap(shadowUv + float2(-halfTexel, -halfTexel), receiverDepth);
    float v10 = directionalVisibilityTap(shadowUv + float2( halfTexel, -halfTexel), receiverDepth);
    float v01 = directionalVisibilityTap(shadowUv + float2(-halfTexel,  halfTexel), receiverDepth);
    float v11 = directionalVisibilityTap(shadowUv + float2( halfTexel,  halfTexel), receiverDepth);
    return lerp(lerp(v00, v10, f.x), lerp(v01, v11, f.x), f.y);
}

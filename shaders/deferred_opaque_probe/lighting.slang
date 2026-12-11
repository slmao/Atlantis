static const float kShadowBias = 0.0015;

float computeShadowFactor(float3 worldPosition) {
    float4 shadowClip = mul(camera.lightSpaceProjection, mul(camera.lightSpaceView, float4(worldPosition, 1.0)));
    float3 shadowNdc = shadowClip.xyz / shadowClip.w;
    float2 shadowUv = shadowNdc.xy * 0.5 + 0.5;
    bool inBounds = all(shadowUv >= float2(0.0, 0.0)) && all(shadowUv <= float2(1.0, 1.0)) &&
                     shadowNdc.z >= 0.0 && shadowNdc.z <= 1.0;
    if (!inBounds) {
        return 1.0;
    }
    float storedDepth = shadowMapSampler.Sample(shadowUv).r;
    return (shadowNdc.z - kShadowBias) <= storedDepth ? 1.0 : 0.0;
}

#include "diffuse_lighting.slang"

uint computeClusterIndex(float3 worldPosition) {
    float4 viewPosition = mul(camera.view, float4(worldPosition, 1.0));
    float4 clip = mul(camera.projection, viewPosition);
    float2 ndc = clip.xy / clip.w;
    int gx = int(camera.clusterGrid.x);
    int gy = int(camera.clusterGrid.y);
    int gz = int(camera.clusterGrid.z);
    int x = clamp(int(floor((ndc.x * 0.5 + 0.5) * float(gx))), 0, gx - 1);
    int y = clamp(int(floor((ndc.y * 0.5 + 0.5) * float(gy))), 0, gy - 1);
    float viewZ = -viewPosition.z;
    int z = 0;
    if (viewZ >= camera.clusterSlicing.y) {
        z = clamp(1 + int(floor(log(viewZ / camera.clusterSlicing.y) * camera.clusterSlicing.w)), 1, gz - 1);
    }
    return uint(x + gx * (y + gy * z));
}

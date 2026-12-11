static const float kFogSeriesThreshold = 1e-3;

float3 evaluateIrradianceSH(float3 direction) {
    float x = direction.x;
    float y = direction.y;
    float z = direction.z;
    float basis[9] = {
        0.282095,
        0.488603 * z,
        0.488603 * y,
        0.488603 * x,
        1.092548 * x * z,
        1.092548 * z * y,
        0.315392 * (3.0 * y * y - 1.0),
        1.092548 * x * y,
        0.546274 * (x * x - z * z)
    };
    float3 result = float3(0.0, 0.0, 0.0);
    for (uint i = 0; i < 9; ++i) {
        result += camera.irradianceSh[i].rgb * basis[i];
    }
    return result;
}

float fogHeightIntegral(float x) {
    if (abs(x) < kFogSeriesThreshold) {
        return 1.0 - x / 2.0 + x * x / 6.0;
    }
    return (1.0 - exp(-x)) / x;
}

float heightFogAmount(float3 worldPosition) {
    float3 toPoint = worldPosition - camera.cameraWorldPosition;
    float h = camera.cameraWorldPosition.y - camera.fog.height;
    float tau = camera.fog.density * length(toPoint) * exp(-camera.fog.heightFalloff * h) *
                fogHeightIntegral(camera.fog.heightFalloff * toPoint.y);
    float f = min(1.0 - exp(-tau), camera.fog.maxOpacity);
    return f;
}

// Expand the same lighting expressions at both use sites to keep the
// ordinary Deferred resolve's arithmetic and shader instructions intact.
#define DEFERRED_DIFFUSE_IBL_TERMS(roughness, metallic, baseColor, normal) \
    float3 fresnel = f0 + (max(float3(1.0 - (roughness)), f0) - f0) * pow(1.0 - ndotv, 5.0); \
    float3 kd = (float3(1.0) - fresnel) * (1.0 - (metallic)); \
    float3 irradiance = max(evaluateIrradianceSH(normal), float3(0.0)); \
    float3 diffuse = kd * (baseColor) * irradiance / kPi

#define DEFERRED_DIFFUSE_VISIBILITY(materialVisibility, visibility) \
    min(materialVisibility, lerp(1.0, visibility, ATLANTIS_SCREEN_AO_STRENGTH))

#ifndef ATLANTIS_AERIAL_FOG_SLANG
#define ATLANTIS_AERIAL_FOG_SLANG

// Spec 0342 / ADR 0376: Aerial-perspective dual-lobe Mie sun in-scattering for height fog.

float3 evaluateFogSunInscatterDelta(float3 worldPos, float3 camPos,
                                    uint dirLightCount, float3 dirLightDir, float3 dirLightColor,
                                    float sunInscatter) {
    if (sunInscatter <= 0.0 || dirLightCount == 0u) {
        return float3(0.0);
    }
    float3 toPoint = worldPos - camPos;
    float lenSq = dot(toPoint, toPoint);
    if (lenSq <= 1e-8) {
        return float3(0.0);
    }
    float3 viewDir = toPoint * rsqrt(lenSq);
    float3 sunDir = normalize(-dirLightDir);
    float cosTheta = max(dot(viewDir, sunDir), 0.0);
    float c2 = cosTheta * cosTheta;
    float c4 = c2 * c2;
    float phase = 0.25 * c2 + 0.75 * (c4 * c4);
    return dirLightColor * (phase * sunInscatter);
}

float3 applyFogSunInscattering(float3 baseFogColor, float3 worldPos, float3 camPos,
                               uint dirLightCount, float3 dirLightDir, float3 dirLightColor,
                               float sunInscatter) {
    return baseFogColor + evaluateFogSunInscatterDelta(
        worldPos, camPos, dirLightCount, dirLightDir, dirLightColor, sunInscatter);
}

#endif

// Spec 0289 R2 / Spec 0290 R2 / Spec 0291 R2 / Spec 0336 R3 / ADR 0326-0328, 0370:
// Shared scene lighting (SH irradiance + optional WorldProbe GI + directional light + up to 64 local point lights)
// and Premultiplied / Additive exponential height fog for all Atlantis VFX shaders.
// Requires ../deferred_opaque_probe/camera.slang and ../deferred_opaque_probe/diffuse_lighting.slang.

#ifdef ATLANTIS_VFX_GI
#include "../diffuse_gi/roma_common.slang"
[[vk::binding(10, 0)]]
StructuredBuffer<WorldProbeParams> probeParamsBuf;
[[vk::binding(11, 0)]]
StructuredBuffer<WorldProbeSlot> probeSlots;
#endif

static const float kVfxLightingPi = 3.14159265;
static const float kVfxPointLightEps = 1e-4;

float3 evaluateVfxAmbientSh(float3 N) {
    float3 sh = max(evaluateIrradianceSH(N), float3(0.0, 0.0, 0.0)) / kVfxLightingPi;
    float shSum = sh.r + sh.g + sh.b;
    float hemi = saturate(N.y * 0.5 + 0.5);
    return (shSum > 1e-4) ? sh : lerp(float3(0.08, 0.09, 0.11), float3(0.24, 0.27, 0.32), hemi);
}

float3 evaluateVfxFogColor(float3 worldPos) {
    float3 fogColor = applyFogSunInscattering(
        camera.fog.color, worldPos, camera.cameraWorldPosition,
        camera.directionalLightCount, camera.directionalLights[0].direction,
        camera.directionalLights[0].color, camera.fog.sunInscatter);
#ifdef ATLANTIS_VFX_GI
    float3 fogSkyAmb = max(camera.irradianceSh[0].rgb * 0.282095, float3(0.0)) / kRomaPi;
    fogColor = evaluateWorldProbeFogColor(probeParamsBuf, probeSlots, camera.cameraWorldPosition,
                                          worldPos, fogColor, fogSkyAmb);
#endif
    return fogColor;
}

// Wrap diffuse + translucent backlight scatter from directional and local scene point lights.
float3 evaluateVfxSpriteLighting(float3 worldPos, float3 worldNormal) {
    float3 N = normalize(worldNormal);
    float3 toCam = camera.cameraWorldPosition - worldPos;
    float toCamLen = length(toCam);
    float3 V = (toCamLen > 1e-4) ? (toCam / toCamLen) : float3(0.0, 0.0, 1.0);

    float3 total = evaluateVfxAmbientSh(N);
#ifdef ATLANTIS_VFX_GI
    float4 gi = evaluateWorldProbeVolumetricDualCascade(probeParamsBuf, probeSlots, worldPos, N, 0.35);
    total = lerp(total, gi.rgb / kVfxLightingPi, saturate(gi.a));
#endif

    uint dirCount = min(camera.directionalLightCount, 1u);
    for (uint i = 0u; i < dirCount; ++i) {
        float3 L = normalize(-camera.directionalLights[i].direction);
        float wrapNoL = saturate(dot(N, L) * 0.5 + 0.5);
        float scatter = 0.22 * pow(saturate(dot(-V, L)), 2.0);
        total += (camera.directionalLights[i].color * camera.directionalLights[i].intensity) *
                 ((wrapNoL + scatter) / kVfxLightingPi);
    }

    uint ptCount = min(camera.pointLightCount, 64u);
    for (uint j = 0u; j < ptCount; ++j) {
        float range = camera.pointLights[j].range;
        if (range <= kVfxPointLightEps) continue;
        float3 toLight = camera.pointLights[j].position - worldPos;
        float dist = max(length(toLight), kVfxPointLightEps);
        float atten = clamp(1.0 - dist / range, 0.0, 1.0);
        if (atten <= 0.0) continue;
        float3 L = toLight / dist;
        float wrapNoL = saturate(dot(N, L) * 0.5 + 0.5);
        float scatter = 0.25 * pow(saturate(dot(-V, L)), 2.0);
        float3 radiance = camera.pointLights[j].color * camera.pointLights[j].intensity * atten;
        total += radiance * ((wrapNoL + scatter) / kVfxLightingPi);
    }
    return total;
}

float3 applyVfxSpriteLightingAndFog(float3 rgb, float3 worldPos, float3 worldNormal,
                                    float lightingInfluence, float fogInfluence, uint premultiplyOutput) {
    float li = saturate(lightingInfluence);
    if (li > 1e-4) {
        rgb *= lerp(float3(1.0, 1.0, 1.0), evaluateVfxSpriteLighting(worldPos, worldNormal), li);
    }
    float fi = saturate(fogInfluence);
    if (fi > 1e-4 && camera.fog.density > 0.0) {
        float fog = saturate(heightFogAmount(worldPos) * fi);
        if (premultiplyOutput != 0u) {
            rgb = lerp(rgb, evaluateVfxFogColor(worldPos), fog);
        } else {
            rgb *= (1.0 - fog);
        }
    }
    return rgb;
}

float3 applyVfxMeshLightingAndFogShared(float3 rgb, float3 worldPos, float3 worldNormal, float glintStrength,
                                        float lightingInfluence, float fogInfluence, uint premultiplyOutput) {
    float li = saturate(lightingInfluence);
    if (li > 1e-4) {
        float3 N = normalize(worldNormal);
        float3 toCam = camera.cameraWorldPosition - worldPos;
        float toCamLen = length(toCam);
        float3 V = (toCamLen > 1e-4) ? (toCam / toCamLen) : float3(0.0, 0.0, 1.0);

        float3 ambient = evaluateVfxAmbientSh(N);
#ifdef ATLANTIS_VFX_GI
        float4 gi = evaluateWorldProbeDualCascade(probeParamsBuf, probeSlots, worldPos, N, V);
        ambient = lerp(ambient, gi.rgb / kVfxLightingPi, saturate(gi.a));
#endif
        float3 directDiff = float3(0.0, 0.0, 0.0);
        float3 directSpec = float3(0.0, 0.0, 0.0);

        uint dirCount = min(camera.directionalLightCount, 1u);
        for (uint i = 0u; i < dirCount; ++i) {
            float3 L = normalize(-camera.directionalLights[i].direction);
            float3 lightRadiance = camera.directionalLights[i].color * camera.directionalLights[i].intensity;
            float ndotl = saturate(dot(N, L));
            float wrapNoL = saturate(dot(N, L) * 0.5 + 0.5);
            float diff = lerp(wrapNoL, ndotl, 0.65);
            directDiff += lightRadiance * (diff / kVfxLightingPi);

            float3 H = normalize(L + V);
            float spec = pow(saturate(dot(N, H)), 24.0) * glintStrength * 0.30;
            directSpec += lightRadiance * spec;
        }

        uint ptCount = min(camera.pointLightCount, 64u);
        for (uint j = 0u; j < ptCount; ++j) {
            float range = camera.pointLights[j].range;
            if (range <= kVfxPointLightEps) continue;
            float3 toLight = camera.pointLights[j].position - worldPos;
            float dist = max(length(toLight), kVfxPointLightEps);
            float atten = clamp(1.0 - dist / range, 0.0, 1.0);
            if (atten <= 0.0) continue;
            float3 L = toLight / dist;
            float3 lightRadiance = camera.pointLights[j].color * camera.pointLights[j].intensity * atten;
            float ndotl = saturate(dot(N, L));
            float wrapNoL = saturate(dot(N, L) * 0.5 + 0.5);
            float diff = lerp(wrapNoL, ndotl, 0.65);
            directDiff += lightRadiance * (diff / kVfxLightingPi);

            float3 H = normalize(L + V);
            float spec = pow(saturate(dot(N, H)), 24.0) * glintStrength * 0.35;
            directSpec += lightRadiance * spec;
        }

        rgb = rgb * lerp(float3(1.0, 1.0, 1.0), ambient + directDiff, li) + directSpec * li;
    }

    float fi = saturate(fogInfluence);
    if (fi > 1e-4 && camera.fog.density > 0.0) {
        float fog = saturate(heightFogAmount(worldPos) * fi);
        if (premultiplyOutput != 0u) {
            rgb = lerp(rgb, evaluateVfxFogColor(worldPos), fog);
        } else {
            rgb *= (1.0 - fog);
        }
    }
    return rgb;
}

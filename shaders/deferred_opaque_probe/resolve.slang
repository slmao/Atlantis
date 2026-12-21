#include "../common/pbr_surface.slang"
#include "records.slang"
#include "camera.slang"

struct ResolvePush {
    float4x4 inverseRelativeProjection;
    float2 inverseExtent;
    uint blackSkyBackground;
    uint padding;
};
[[vk::push_constant]] ConstantBuffer<ResolvePush> resolve;

[[vk::binding(1, 0)]] Sampler2D<float4> surfaceImage;
[[vk::binding(2, 0)]] Sampler2D<float4> shadingImage;
[[vk::binding(3, 0)]] Sampler2D<float4> payloadImage;
[[vk::binding(4, 0)]] Sampler2D<float> depthImage;
[[vk::binding(5, 0)]] Sampler2D shadowMapSampler;
#if PROBE_LOCAL_SHADOW
#define ATLANTIS_LOCAL_SHADOW_BINDING 6
#include "../common/local_shadow.slang"
#endif
#if PROBE_ENVIRONMENT
[[vk::binding(6 + PROBE_LOCAL_SHADOW, 0)]] SamplerCube environmentSampler;
[[vk::binding(7 + PROBE_LOCAL_SHADOW, 0)]] Sampler2D dfgLutSampler;
#endif
#if PROBE_SCREEN_AO
[[vk::binding(8 + PROBE_LOCAL_SHADOW, 0)]] Sampler2D visibilitySampler;
#endif
#if PROBE_DIFFUSE_GI
#include "../diffuse_gi/roma_common.slang"
[[vk::binding(10, 0)]] StructuredBuffer<WorldProbeParams> probeParamsBuf;
[[vk::binding(11, 0)]] StructuredBuffer<WorldProbeSlot> probeSlots;
[[vk::binding(12, 0)]] StructuredBuffer<ScreenProbeParams> screenParamsBuf;
[[vk::binding(13, 0)]] StructuredBuffer<ScreenProbeAnchor> screenAnchors;
#endif

#include "lighting.slang"

struct VertexInput {
    [[vk::location(0)]] float2 position;
};
[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    return float4(input.position, 0.0, 1.0);
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int3 address = int3(int2(position.xy), 0);
    float2 ndc = position.xy * resolve.inverseExtent * 2.0 - 1.0;
    float4 payload = payloadImage.Load(address);
    if (payload.a == 0.0) {
#if PROBE_DIFFUSE_GI
        if (resolve.padding != 0u) return float4(0.0, 0.0, 0.0, 1.0);
#endif
        if (resolve.blackSkyBackground != 0) return float4(0.0, 0.0, 0.0, 1.0);
#if PROBE_ENVIRONMENT
        float3 viewRay = normalize(float3(ndc.x / camera.projection[0][0], ndc.y / camera.projection[1][1], -1.0));
        float3 direction = normalize(mul(transpose((float3x3)camera.view), viewRay));
        return environmentSampler.SampleLevel(direction, 0.0);
#else
        return float4(0.05, 0.05, 0.08, 1.0);
#endif
    }

    if (payload.a == 3.0) {
#if PROBE_DIFFUSE_GI
        if (resolve.padding != 0u) return float4(0.0, 0.0, 0.0, 1.0);
#endif
        return float4(payload.rgb, 1.0);
    }

    float depth = depthImage.Load(address);
    float viewDistance = camera.projection[2][3] / (depth + camera.projection[2][2]);
    float3 relativePosition = mul(resolve.inverseRelativeProjection, float4(ndc, 0.0, 1.0)).xyz * viewDistance;
    float3 worldPosition = camera.cameraWorldPosition + relativePosition;
    float3 dWorldDx = ddx(worldPosition);
    float3 dWorldDy = ddy(worldPosition);
    float4 base = surfaceImage.Load(address);
    float4 shading = shadingImage.Load(address);
    PbrSurface surface;
    surface.baseColor = base.rgb;
    surface.coverageAlpha = 1.0;
    surface.materialVisibility = base.a;
    surface.normal = decodeOctahedralNormal(shading.xy);
    surface.roughness = shading.z;
    surface.metallic = shading.w;
    surface.emissive = payload.rgb;

    float alpha = max(surface.roughness * surface.roughness, kMinAlpha);
    float3 f0 = lerp(float3(0.04), surface.baseColor, surface.metallic);
    float3 diffuseColor = surface.baseColor * (1.0 - surface.metallic);
    float3 normal = surface.normal;
    float3 view = normalize(-relativePosition);
    float ndotv = max(dot(normal, view), kMinDot);
#if PROBE_ENVIRONMENT
    bool hasIbl = payload.a == 2.0
#if PROBE_SCREEN_AO
        || payload.a == 4.0
#endif
        ;
    float2 dfg = hasIbl ? dfgLutSampler.SampleLevel(float2(ndotv, surface.roughness), 0.0).rg : float2(0.0);
    float3 energyComp = hasIbl ? evaluatePbrSpecularEnergyCompensation(f0, dfg) : float3(1.0);
#else
    float3 energyComp = float3(1.0);
#endif
    float3 accumulated = float3(0.0);
#if PROBE_DIFFUSE_GI
    if (resolve.padding == 0u)
#endif
    {
        for (uint i = 0; i < camera.directionalLightCount; ++i) {
            float3 light = -camera.directionalLights[i].direction;
            float ndotl = max(dot(normal, light), 0.0);
            if (ndotl > 0.0) {
                float3 radiance = camera.directionalLights[i].color * camera.directionalLights[i].intensity;
                float3 brdf = evaluatePbrDirect(surface, view, light, ndotl, alpha, f0, diffuseColor, energyComp);
                accumulated += computeShadowFactor(worldPosition, normal, ndotl, dWorldDx, dWorldDy) * brdf * radiance * ndotl;
            }
        }

        uint cluster = computeClusterIndex(worldPosition);
        uint4 pair = camera.clusterMasks[cluster >> 1];
        uint2 mask = (cluster & 1u) != 0u ? pair.zw : pair.xy;
        for (uint word = 0; word < 2; ++word) {
            uint bits = word == 0 ? mask.x : mask.y;
            while (bits != 0) {
                uint index = word * 32u + firstbitlow(bits);
                bits &= bits - 1u;
                PointLightGpu point = camera.pointLights[index];
                float3 toLight = point.position - worldPosition;
                float distance = max(length(toLight), 1e-4);
                float3 light = toLight / distance;
                float ndotl = max(dot(normal, light), 0.0);
                float attenuation = clamp(1.0 - distance / point.range, 0.0, 1.0);
                if (ndotl > 0.0 && attenuation > 0.0) {
#if PROBE_LOCAL_SHADOW
                    attenuation *= pointShadowVisibility(camera._pad1.x, index, -toLight, point.range, ndotl);
#endif
                    float3 radiance = point.color * point.intensity * attenuation;
                    float3 brdf = evaluatePbrDirect(surface, view, light, ndotl, alpha, f0, diffuseColor, energyComp);
                    accumulated += brdf * radiance * ndotl;
                }
            }
        }
    }
#if PROBE_DIFFUSE_GI
    bool receivesGi = depth < 1.0 && (payload.a == 1.0 || payload.a == 2.0 || payload.a == 4.0) &&
                      surface.metallic <= 0.95 && isfinite(viewDistance) && viewDistance > 0.0 &&
                      viewDistance <= 65000.0 && all(isfinite(normal)) && dot(normal, normal) >= 0.5;
    float ws = 0.0;
    float ww = 0.0;
    float3 screenIrrRgb = float3(0.0);
    float3 blendedIrr = float3(0.0);
    float totalGiWeight = 0.0;
    if (receivesGi) {
        WorldProbeParams wp = probeParamsBuf[0];
        if ((wp.surfaceCacheInfo.w & 1u) != 0u) {
            ScreenProbeParams sp = screenParamsBuf[0];
            float4 screenIrr = evaluateScreenProbeIrradiance(screenAnchors, sp, int2(position.xy),
                                                             worldPosition, normal, viewDistance);
            ws = saturate(screenIrr.a * sp.projectionOffsetAndPad.z);
            screenIrrRgb = screenIrr.rgb;
        }
        if (ws < 1.0) {
            float4 worldIrr = evaluateWorldProbeIrradiance(probeSlots, wp, worldPosition, normal, view);
            ww = (1.0 - ws) * worldIrr.a;
            blendedIrr = ws * screenIrrRgb + ww * worldIrr.rgb;
        } else {
            blendedIrr = screenIrrRgb;
        }
        totalGiWeight = saturate(ws + ww);
    }
    if (resolve.padding != 0u) {
        if (!receivesGi) return float4(0.0, 0.0, 0.0, 1.0);
        if (resolve.padding == 2u) return float4(ww, ww, ww, 1.0);
        if (resolve.padding == 3u) return float4(ws, ws, ws, 1.0);
        float3 respScale = diffuseColor / kRomaPi;
#if PROBE_ENVIRONMENT
        if (hasIbl) {
            float3 specAlbedoDbg = evaluatePbrSpecularAlbedo(f0, dfg, energyComp);
            float3 kdDbg = evaluatePbrDiffuseIblWeight(specAlbedoDbg, surface.metallic);
            float3 diffVisDbg = float3(surface.materialVisibility);
#if PROBE_SCREEN_AO
            if (payload.a == 2.0) {
                diffVisDbg = DEFERRED_DIFFUSE_VISIBILITY(surface.materialVisibility,
                                                         visibilitySampler.Load(address).r, surface.baseColor);
            }
#endif
            respScale = (kdDbg * surface.baseColor / kRomaPi) * diffVisDbg;
        }
#endif
        if (resolve.padding == 4u) return float4(max(respScale * screenIrrRgb * ws, 0.0), 1.0);
        return float4(max(respScale * blendedIrr, 0.0), 1.0);
    }
#endif

#if PROBE_ENVIRONMENT
    if (hasIbl) {
        float3 specAlbedo = evaluatePbrSpecularAlbedo(f0, dfg, energyComp);
        DEFERRED_DIFFUSE_IBL_TERMS(specAlbedo, surface.metallic, surface.baseColor, normal);
        float lod = evaluatePbrEnvironmentMipLevel(surface.roughness, 8.0);
        float3 dominantDir = evaluatePbrSpecularDominantDirection(normal, view, surface.roughness);
        float3 prefiltered = environmentSampler.SampleLevel(dominantDir, lod).rgb;
        float3 specIbl = prefiltered * specAlbedo;
#if PROBE_DIFFUSE_GI
        float3 diffuseVis = float3(surface.materialVisibility);
        float specularVis = surface.materialVisibility;
#if PROBE_SCREEN_AO
        if (payload.a == 2.0) {
            float visibility = visibilitySampler.Load(address).r;
            float aoVis = lerp(1.0, visibility, ATLANTIS_SCREEN_AO_STRENGTH);
            diffuseVis = min(float3(surface.materialVisibility), evaluatePbrMultiBounceAo(aoVis, surface.baseColor));
            specularVis = min(surface.materialVisibility, evaluatePbrSpecularOcclusion(ndotv, aoVis, surface.roughness));
        }
#endif
        float3 diffuseTerm = diffuseVis * diffuse;
        if (receivesGi) {
            float3 responseGi = (kd * surface.baseColor / kRomaPi) * diffuseVis * blendedIrr;
            diffuseTerm = responseGi + (1.0 - totalGiWeight) * diffuseTerm;
        }
        accumulated += diffuseTerm + specularVis * specIbl;
#else
        float3 indirect = surface.materialVisibility * (diffuse + specIbl);
#if PROBE_SCREEN_AO
        if (payload.a == 2.0) {
            // Full-resolution visibility shares the GBuffer's pixel grid. Use its
            // integer address so AO sampling does not change NDC rounding.
            float visibility = visibilitySampler.Load(address).r;
            float aoVis = lerp(1.0, visibility, ATLANTIS_SCREEN_AO_STRENGTH);
            float3 diffuseVisibility =
                min(float3(surface.materialVisibility), evaluatePbrMultiBounceAo(aoVis, surface.baseColor));
            float specularVisibility =
                min(surface.materialVisibility, evaluatePbrSpecularOcclusion(ndotv, aoVis, surface.roughness));
            indirect += (diffuseVisibility - float3(surface.materialVisibility)) * diffuse;
            if (specularVisibility < surface.materialVisibility)
                indirect += (specularVisibility - surface.materialVisibility) * specIbl;
        }
#endif
        accumulated += indirect;
#endif
    }
#if PROBE_DIFFUSE_GI
    else if (receivesGi) {
        accumulated += (diffuseColor / kRomaPi) * blendedIrr;
    }
#endif
#elif PROBE_DIFFUSE_GI
    if (receivesGi) {
        accumulated += (diffuseColor / kRomaPi) * blendedIrr;
    }
#endif
    float3 color = accumulated + surface.emissive;
    if (camera.fog.density > 0.0) {
        float fog = heightFogAmount(worldPosition);
        color = color * (1.0 - fog) + camera.fog.color * fog;
    }
    return float4(color, 1.0);
}

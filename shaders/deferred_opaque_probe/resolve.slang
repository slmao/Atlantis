#include "../common/pbr_surface.slang"
#include "records.slang"
#include "camera.slang"

struct ResolvePush {
    float4x4 inverseRelativeProjection;
    float2 inverseExtent;
    uint blackSkyBackground;
    uint padding;
    // Spec 0315 / ADR 0349: x=strength [0,1], y=lengthMeters, z=thicknessMeters, w=distanceScale.
    float4 contactShadowParams;
    // Spec 0335 / ADR 0369: shoreline wetness band (y <= 0 disables cleanly).
    float4 waterWetnessParams; // x=waterLevelY, y=heightMeters, z=darkening, w=roughnessCap
    float4 waterWetnessBounds; // x=minX, y=minZ, z=maxX, w=maxZ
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
#include "../diffuse_gi/surfel_common.slang"
#include "../common/local_light_area.slang"
[[vk::binding(10, 0)]] StructuredBuffer<WorldProbeParams> probeParamsBuf;
[[vk::binding(11, 0)]] StructuredBuffer<WorldProbeSlot> probeSlots;
[[vk::binding(12, 0)]] StructuredBuffer<uint> screenOrSurfelIndexBuf;
[[vk::binding(13, 0)]] StructuredBuffer<uint4> screenOrSurfelDataBuf;
#endif

#include "lighting.slang"

// Spec 0315 / ADR 0349: full-resolution directional screen-space contact shadow trace against opaque depthImage.
float evaluateContactShadow(float3 worldPosition, float3 normal, float3 lightDir, float2 fragPixel, float4 params) {
    float strength = clamp(params.x, 0.0, 1.0);
    if (strength <= 0.0) {
        return 1.0;
    }

    float viewDist = length(worldPosition - camera.cameraWorldPosition);
    float baseLen = clamp(params.y, 0.05, 8.0);
    float baseThick = clamp(params.z, 0.01, 4.0);
    float distScale = clamp(params.w, 0.0, 0.1);
    float rayLen = clamp(baseLen + viewDist * distScale, baseLen, 6.0);
    float thick = max(baseThick, rayLen * 0.25);

    float3 startWorld = worldPosition + normal * (0.015 + 0.0005 * viewDist);
    float3 startView = mul(camera.view, float4(startWorld, 1.0)).xyz;
    if (startView.z >= -0.05) {
        return 1.0;
    }

    float3 endWorld = startWorld + lightDir * rayLen;
    float3 endView = mul(camera.view, float4(endWorld, 1.0)).xyz;
    if (endView.z > -0.05) {
        float denom = endView.z - startView.z;
        if (abs(denom) < 1e-5) {
            return 1.0;
        }
        float tClip = saturate((-0.05 - startView.z) / denom);
        if (tClip <= 0.01) {
            return 1.0;
        }
        endView = lerp(startView, endView, tClip);
    }

    float4 startClip = mul(camera.projection, float4(startView, 1.0));
    float4 endClip = mul(camera.projection, float4(endView, 1.0));

    float jitter = frac(52.9829189 * frac(dot(fragPixel, float2(0.06711056, 0.00583715))));
    static const int kContactSteps = 12;
    float hitFactor = 0.0;

    for (int i = 0; i < kContactSteps; ++i) {
        float t = (float(i) + 0.25 + jitter * 0.75) / float(kContactSteps);
        float4 sampleClip = lerp(startClip, endClip, t);
        if (sampleClip.w <= 1e-4) {
            break;
        }
        float2 uv = (sampleClip.xy / sampleClip.w) * 0.5 + 0.5;
        if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0) {
            break;
        }

        float sampledDepth = depthImage.SampleLevel(uv, 0.0);
        if (sampledDepth < 0.999999) {
            float sceneZ = camera.projection[2][3] / (sampledDepth + camera.projection[2][2]);
            float rayZ = -lerp(startView.z, endView.z, t);
            float delta = rayZ - sceneZ;
            float depthBias = max(0.01, 0.001 * rayZ);
            if (delta > depthBias && delta < thick) {
                float tailFade = 1.0 - smoothstep(0.7, 1.0, t);
                float2 edgeDist = min(uv, 1.0 - uv);
                float edgeFade = saturate(min(edgeDist.x, edgeDist.y) / 0.04);
                hitFactor = max(hitFactor, tailFade * edgeFade);
                if (hitFactor >= 0.99) {
                    break;
                }
            }
        }
    }

    return 1.0 - hitFactor * strength;
}

#if PROBE_DIFFUSE_GI
// Spec 0365 / ADR 0398 D2: 8-stratum (4x2 along longer axis) smooth screen-space soft penumbra for analytic Area Lights.
float evaluateAreaLightScreenShadow(AreaLightGpu light, float3 worldPosition, float3 normal,
                                    float2 fragPixel, uint lightIdx, uint frameIdx) {
    float3 center = light.centerAndHalfW.xyz;
    float halfW = light.centerAndHalfW.w;
    float3 right = light.rightAndHalfH.xyz;
    float halfH = light.rightAndHalfH.w;
    float3 up = light.upAndRange.xyz;

    float viewDist = length(worldPosition - camera.cameraWorldPosition);
    bool splitU = (halfW >= halfH);
    float2 tPhase = float2(float(frameIdx & 63u) * 5.588238, float(frameIdx & 63u) * 5.588238);
    float ignBase = frac(52.9829189 * frac(dot(fragPixel + tPhase + float2(float(lightIdx * 13u), float(lightIdx * 23u)),
                                               float2(0.06711056, 0.00583715))));

    float visSum = 0.0;
    float aboveCount = 0.0;
    static const int kAreaShadowSteps = 12;

    [loop]
    for (uint s = 0u; s < 8u; ++s) {
        // Fixed 4x2 stratified card centers along the longer axis eliminate pixel-level halftone/checkerboard noise.
        float maj = (-0.75 + 0.50 * float(s & 3u));
        float minv = (-0.50 + 1.00 * float(s >> 2u));
        float u = (splitU ? maj : minv) * halfW;
        float v = (splitU ? minv : maj) * halfH;
        float3 samplePt = center + right * u + up * v;
        float3 rawToPt = samplePt - worldPosition;
        float rawDist = length(rawToPt);
        if (!isfinite(rawDist) || rawDist <= 0.08) continue;
        float3 rayDir = rawToPt / rawDist;
        float ndotlRay = dot(rayDir, normal);
        if (ndotlRay <= 0.04) continue;

        aboveCount += 1.0;
        // Slope-scaled normal + forward lift eliminates grazing wall & curved-sphere self-shadowing.
        float normalLift = 0.035 + 0.035 * (1.0 - saturate(ndotlRay)) + 0.0018 * viewDist;
        float forwardLift = min(rawDist * 0.15, 0.05 + 0.012 * viewDist);
        float3 startWorld = worldPosition + normal * normalLift + rayDir * forwardLift;
        float3 startView = mul(camera.view, float4(startWorld, 1.0)).xyz;
        if (startView.z >= -0.05) {
            visSum += 1.0;
            continue;
        }
        float4 startClip = mul(camera.projection, float4(startView, 1.0));

        float remDist = rawDist - forwardLift;
        float segLen = min(remDist * 0.92, 8.0);
        if (segLen <= 0.08) {
            visSum += 1.0;
            continue;
        }
        float3 endWorld = startWorld + rayDir * segLen;
        float3 endView = mul(camera.view, float4(endWorld, 1.0)).xyz;
        float clipScale = 1.0;
        if (endView.z > -0.05) {
            float denom = endView.z - startView.z;
            if (abs(denom) < 1e-5) {
                visSum += 1.0;
                continue;
            }
            clipScale = saturate((-0.05 - startView.z) / denom);
            if (clipScale <= 0.01) {
                visSum += 1.0;
                continue;
            }
            endView = lerp(startView, endView, clipScale);
        }

        float4 endClip = mul(camera.projection, float4(endView, 1.0));
        float stepJitter = frac(ignBase + float(s) * 0.3819660);
        float hitFactor = 0.0;
        float clippedLen = segLen * clipScale;
        float slopeBias = 0.045 + 0.065 * (1.0 - saturate(ndotlRay));

        for (int i = 0; i < kAreaShadowSteps; ++i) {
            float t = (float(i) + 0.35 + stepJitter * 0.55) / float(kAreaShadowSteps);
            float travelDist = t * clippedLen;
            if (travelDist < 0.08) continue;
            float4 sampleClip = lerp(startClip, endClip, t);
            if (sampleClip.w <= 1e-4) break;
            float2 uv = (sampleClip.xy / sampleClip.w) * 0.5 + 0.5;
            if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0) break;

            float sampledDepth = depthImage.SampleLevel(uv, 0.0);
            if (sampledDepth < 0.999999) {
                float sceneZ = camera.projection[2][3] / (sampledDepth + camera.projection[2][2]);
                float rayZ = -lerp(startView.z, endView.z, t);
                float delta = rayZ - sceneZ;
                float depthBias = max(slopeBias, 0.008 * rayZ);
                float thick = clamp(0.18 + 0.36 * travelDist, 0.18, 2.4);
                if (delta > depthBias && delta < thick) {
                    float entrySoft = smoothstep(depthBias, depthBias + max(0.03, 0.05 * travelDist), delta);
                    float exitSoft = 1.0 - smoothstep(thick * 0.85, thick, delta);
                    float2 edgeDist = min(uv, 1.0 - uv);
                    float edgeFade = saturate(min(edgeDist.x, edgeDist.y) / 0.03);
                    hitFactor = max(hitFactor, entrySoft * exitSoft * edgeFade);
                    if (hitFactor >= 0.99) break;
                }
            }
        }
        visSum += (1.0 - hitFactor);
    }
    return (aboveCount > 0.5) ? saturate(visSum / aboveCount) : 1.0;
}
#endif

float wetnessHash21(float2 p) {
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float wetnessNoise2D(float2 p) {
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    return lerp(lerp(wetnessHash21(i), wetnessHash21(i + float2(1.0, 0.0)), u.x),
                lerp(wetnessHash21(i + float2(0.0, 1.0)), wetnessHash21(i + float2(1.0, 1.0)), u.x), u.y);
}

// Physically darken porous albedo and smooth micro-roughness across the capillary/splash band above waterLevelY.
void applyShorelineWetness(inout PbrSurface surface, float3 worldPosition, float4 params, float4 bounds) {
    if (params.y <= 0.0) return;
    float inX = saturate((min(worldPosition.x - bounds.x, bounds.z - worldPosition.x) + 2.0) * 0.5);
    float inZ = saturate((min(worldPosition.z - bounds.y, bounds.w - worldPosition.z) + 2.0) * 0.5);
    float inBounds = inX * inZ;
    if (inBounds <= 0.0) return;
    float breakup = 0.78 + 0.44 * wetnessNoise2D(worldPosition.xz * 0.75);
    float dh = worldPosition.y - params.x;
    float heightMask = 1.0 - smoothstep(0.0, max(params.y * breakup, 0.02), max(dh, 0.0));
    float porosity = (1.0 - surface.metallic) * saturate(surface.normal.y * 0.45 + 0.70);
    float wet = saturate(heightMask * inBounds * porosity);
    if (wet <= 0.0) return;
    surface.baseColor *= lerp(1.0, 1.0 - clamp(params.z, 0.0, 0.85), wet);
    surface.roughness = lerp(surface.roughness, min(surface.roughness, clamp(params.w, 0.04, 0.60)), wet);
}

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
    float baseClass = baseDeferredMaterialClass(payload.a);
    if (payload.a == 0.0) {
#if PROBE_DIFFUSE_GI
        if (resolve.padding != 0u) return float4(0.0, 0.0, 0.0, 1.0);
#endif
        if (resolve.blackSkyBackground != 0) return float4(0.0, 0.0, 0.0, 1.0);
        if (camera.skyAtmosphere.skyParams0.x > 0.5) {
            float3 viewRay = normalize(float3(ndc.x / camera.projection[0][0], ndc.y / camera.projection[1][1], -1.0));
            float3 direction = normalize(mul(transpose((float3x3)camera.view), viewRay));
            bool hasSun = camera.directionalLightCount > 0u;
            float3 toSun = hasSun ? normalize(-camera.directionalLights[0].direction) : float3(0.0, 1.0, 0.0);
            float3 sunColor = hasSun ? camera.directionalLights[0].color : float3(1.0, 1.0, 1.0);
            float sunIntensity = hasSun ? camera.directionalLights[0].intensity : 0.0;
            return float4(evaluateProceduralSky(direction, toSun, sunColor, sunIntensity, hasSun, camera.skyAtmosphere,
                                                0.0, camera.cameraWorldPosition.xz),
                          1.0);
        }
#if PROBE_ENVIRONMENT
        float3 viewRay = normalize(float3(ndc.x / camera.projection[0][0], ndc.y / camera.projection[1][1], -1.0));
        float3 direction = normalize(mul(transpose((float3x3)camera.view), viewRay));
        return environmentSampler.SampleLevel(direction, 0.0);
#else
        return float4(0.05, 0.05, 0.08, 1.0);
#endif
    }

    if (baseClass == 3.0) {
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
    applyShorelineWetness(surface, worldPosition, resolve.waterWetnessParams, resolve.waterWetnessBounds);

    float alpha = max(surface.roughness * surface.roughness, kMinAlpha);
    float3 f0 = lerp(float3(0.04), surface.baseColor, surface.metallic);
    float3 diffuseColor = surface.baseColor * (1.0 - surface.metallic);
    float3 normal = surface.normal;
    float3 view = normalize(-relativePosition);
    float ndotv = max(dot(normal, view), kMinDot);
#if PROBE_ENVIRONMENT
    bool hasIbl = baseClass == 2.0
#if PROBE_SCREEN_AO
        || baseClass == 4.0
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
        float foliageTranslucency = camera.skyAtmosphere.cloudParams1.w;
        bool hasFoliageSss = isDeferredFoliageClass(payload.a) && foliageTranslucency > 1e-4;
        for (uint i = 0; i < camera.directionalLightCount; ++i) {
            float3 light = -camera.directionalLights[i].direction;
            float ndotl = max(dot(normal, light), 0.0);
            if (ndotl > 0.0 || hasFoliageSss) {
                float3 radiance = camera.directionalLights[i].color * camera.directionalLights[i].intensity;
                float shadow = 0.0;
                if (ndotl > 0.0) {
                    float3 brdf = evaluatePbrDirect(surface, view, light, ndotl, alpha, f0, diffuseColor, energyComp);
                    shadow = computeShadowFactor(worldPosition, normal, ndotl, dWorldDx, dWorldDy, position.xy);
                    if (i == 0u && shadow > 0.001 && resolve.contactShadowParams.x > 0.0) {
                        shadow *= evaluateContactShadow(worldPosition, normal, normalize(light), position.xy,
                                                        resolve.contactShadowParams);
                    }
                    accumulated += shadow * brdf * radiance * ndotl;
                } else {
                    float backNdotL = max(dot(-normal, light), 0.0);
                    shadow = computeShadowFactor(worldPosition, -normal, backNdotL, dWorldDx, dWorldDy, position.xy);
                }
                // Spec 0360 / ADR 0394 D3: two-sided thin-leaf backlit subsurface transmission.
                if (hasFoliageSss) {
                    float3 lightDir = normalize(light);
                    float3 backH = normalize(lightDir + normal * 0.45);
                    float viewBack = pow(saturate(dot(view, -backH)), 3.2);
                    float wrapBack = saturate(dot(-normal, lightDir) * 0.65 + 0.35);
                    float cloudVis = evaluateCloudShadowFactor(worldPosition, lightDir, camera.skyAtmosphere);
                    float sssVis = lerp(0.25 * cloudVis, 1.0, shadow);
                    float3 leafTint = surface.baseColor * float3(1.18, 1.24, 0.72);
                    accumulated += leafTint * ((1.0 - surface.metallic) * foliageTranslucency * 0.31830989) *
                                   (viewBack * 0.72 + wrapBack * 0.28) * sssVis * radiance;
                }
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
                if (camera.spotCones[index].packedCones != 0u) {
                    attenuation *= evaluateSpotAttenuation(camera.spotCones[index], light);
                }
                if (ndotl > 0.0 && attenuation > 0.0) {
#if PROBE_LOCAL_SHADOW
                    attenuation *= pointShadowVisibility(camera._pad1.x, index, -toLight, normal, point.range, ndotl);
#endif
                    float3 radiance = point.color * point.intensity * attenuation;
                    float3 brdf = evaluatePbrDirect(surface, view, light, ndotl, alpha, f0, diffuseColor, energyComp);
                    accumulated += brdf * radiance * ndotl;
                }
            }
        }
#if PROBE_DIFFUSE_GI
        // Spec 0342 / Spec 0365 / ADR 0398 D2: Analytic rectangular Area Lights + stratified screen-space soft shadows.
        uint areaCount = activeAreaLightCount(probeParamsBuf[0]);
        uint areaFrameIdx = probeParamsBuf[0].frameState.x;
        for (uint ai = 0u; ai < areaCount; ++ai) {
            AreaLightGpu areaLight = loadAreaLight(probeParamsBuf, ai);
            float3 areaContrib =
                evaluateAreaLightDirectPbr(areaLight, surface, worldPosition, view, alpha, f0, diffuseColor, energyComp);
            if (dot(areaContrib, float3(1.0)) > 1e-6) {
                accumulated += areaContrib * evaluateAreaLightScreenShadow(areaLight, worldPosition, normal,
                                                                           position.xy, ai, areaFrameIdx);
            }
        }
#endif
    }
#if PROBE_DIFFUSE_GI
    bool receivesGi = depth < 1.0 && (baseClass == 1.0 || baseClass == 2.0 || baseClass == 4.0) &&
                      surface.metallic <= 0.95 && isfinite(viewDistance) && viewDistance > 0.0 &&
                      viewDistance <= 65000.0 && all(isfinite(normal)) && dot(normal, normal) >= 0.5;
    float ws = 0.0;
    float ww = 0.0;
    float3 screenIrrRgb = float3(0.0);
    float3 blendedIrr = float3(0.0);
    float totalGiWeight = 0.0;
    float3 surfelBentNormal = normal;
    float surfelBentAo = 1.0;
    float surfelBentDirMod = 1.0;
    float surfelBentWeight = 0.0;
    float farFieldSkyVis = 1.0;
    float farFieldSpecVis = 1.0;
    float3 farFieldBounceIrr = float3(0.0);
    float farFieldWeight = 0.0;
    if (receivesGi) {
        WorldProbeParams wp = probeParamsBuf[0];
        bool hasFar = (wp.surfaceCacheInfo.w & 4u) != 0u;
        float nearScreenFade = 1.0;
        if (hasFar) {
            // Spec 0284: ScreenProbe only traces the Near ROMA volume; fade it out smoothly before the Near boundary.
            float3 nearHalf = (wp.volumeHalfExtentsAndBeta.x > 0.0) ? wp.volumeHalfExtentsAndBeta.xyz
                                                                    : float3(wp.volumeCenterAndHalf.w);
            float3 nearMargin = max(nearHalf * 0.125, float3(0.25));
            float3 nearOver = max(abs(worldPosition - wp.volumeCenterAndHalf.xyz) - (nearHalf - nearMargin),
                                  float3(0.0)) / nearMargin;
            nearScreenFade = saturate(1.0 - max(nearOver.x, max(nearOver.y, nearOver.z)));
        }
        if ((wp.surfaceCacheInfo.w & 8u) != 0u && nearScreenFade > 0.0) {
            float3 geoCross = cross(dWorldDx, dWorldDy);
            float geoLen2 = dot(geoCross, geoCross);
            float3 pixelGeoN = normal;
            if (isfinite(geoLen2) && geoLen2 > 1e-12) {
                float3 candGeoN = geoCross * rsqrt(geoLen2);
                if (dot(candGeoN, normal) < 0.0) candGeoN = -candGeoN;
                if (dot(candGeoN, normal) >= 0.45) pixelGeoN = candGeoN;
            }
            float surfelBlendScale = 1.0;
            float3 sBentN = pixelGeoN;
            float sBentAo = 1.0;
            float4 surfelIrr = evaluateSurfelIrradiance(screenOrSurfelIndexBuf, screenOrSurfelDataBuf,
                                                        int2(position.xy), worldPosition, pixelGeoN, normal,
                                                        viewDistance, surfelBlendScale, sBentN, sBentAo);
            ws = saturate(surfelIrr.a * surfelBlendScale) * nearScreenFade;
            screenIrrRgb = surfelIrr.rgb;
            surfelBentNormal = sBentN;
            surfelBentAo = sBentAo;
            surfelBentWeight = ws;
            // Subtle normal-map micro-cavity alignment against unoccluded surfel bent normal (Spec 0342 / ADR 0376 D1).
            float bentAlign = saturate(dot(normal, sBentN));
            float geoAlign = max(dot(pixelGeoN, sBentN), 0.25);
            surfelBentDirMod = lerp(1.0, saturate(bentAlign / geoAlign), ws * (1.0 - sBentAo) * 0.45);
        } else if ((wp.surfaceCacheInfo.w & 1u) != 0u && nearScreenFade > 0.0) {
            float screenBlendScale = 1.0;
            float4 screenIrr = evaluateScreenProbeIrradiancePacked(screenOrSurfelIndexBuf, screenOrSurfelDataBuf,
                                                                   int2(position.xy), worldPosition, normal,
                                                                   viewDistance, screenBlendScale);
            ws = saturate(screenIrr.a * screenBlendScale) * nearScreenFade;
            screenIrrRgb = screenIrr.rgb;
        }
        if (ws < 1.0) {
            // Spec 0284: true single call-site cascade selector (Near inside core, Far outside Near, 2-cascade blend
            // only in the thin 1.5-cell border ring) preserves Wave 7B VGPR occupancy.
            uint firstCascade = 0u;
            uint lastCascade = 0u;
            if (hasFar) {
                float3 biasedNear = worldPosition + normal * wp.biasAndTemporal.x + view * wp.biasAndTemporal.y;
                float3 gcNear = (biasedNear - wp.gridOriginAndSpacing.xyz) / max(wp.gridOriginAndSpacing.w, 1e-4);
                float3 overNear = max(max(-gcNear, gcNear - float3(int3(wp.gridDimsAndTotal.xyz) - 1)), float3(0.0));
                float nearGeo = saturate(1.0 - max(max(overNear.x, max(overNear.y, overNear.z)) - 0.5, 0.0) / 1.5);
                firstCascade = (nearGeo > 0.001) ? 0u : 1u;
                lastCascade = (nearGeo < 0.999) ? 1u : 0u;
            }
            float4 worldIrr = float4(0.0);
            [loop]
            for (uint c = firstCascade; c <= lastCascade; ++c) {
                WorldProbeParams cp = (c == 0u) ? wp : probeParamsBuf[1];
                uint slotOff = (c == 0u) ? 0u : wp.gridDimsAndTotal.w;
                float4 cIrr = evaluateWorldProbeIrradiance(probeSlots, cp, slotOff, worldPosition, normal, view,
                                                           c != 0u);
                if (c == 0u) {
                    worldIrr = cIrr;
                } else {
                    float farW = (1.0 - worldIrr.a) * cIrr.a;
                    float combW = worldIrr.a + farW;
                    if (combW > 1e-6) {
                        worldIrr = float4((worldIrr.rgb * worldIrr.a + cIrr.rgb * farW) / combW, saturate(combW));
                    }
                }
            }
            ww = (1.0 - ws) * worldIrr.a;
            blendedIrr = ws * screenIrrRgb + ww * worldIrr.rgb;
        } else {
            blendedIrr = screenIrrRgb;
        }
        totalGiWeight = saturate(ws + ww);
        if (isDeferredFoliageClass(payload.a)) {
            // Spec 0336 / ADR 0370 D1: lean single-probe back-face transmission keeps Wave 7B VGPR occupancy intact.
            static const float kFoliageTransmission = 0.35;
            float4 backIrr = evaluateWorldProbeBackfaceFast(probeParamsBuf, probeSlots, worldPosition, -normal);
            float tBack = kFoliageTransmission * saturate(backIrr.a);
            blendedIrr = lerp(blendedIrr, backIrr.rgb, tBack);
            totalGiWeight = saturate(max(totalGiWeight, tBack));
            ww = max(ww, tBack * (1.0 - ws));
        }
        // Spec 0352 / ADR 0386 D3: cold-branch Far-Field Sky Visibility & macro bounce strictly outside core GI (< 1.0).
        if ((totalGiWeight < 0.999 || resolve.padding == 6u) &&
            (wp.surfaceCacheInfo.w & kWorldProbeFlagHasFarField) != 0u) {
            FarFieldSkyGiSample ff = evaluateFarFieldSkyGi(probeParamsBuf, probeSlots, worldPosition, normal,
                                                           isDeferredFoliageClass(payload.a));
            farFieldSkyVis = ff.skyVis;
            farFieldSpecVis = ff.specSkyVis;
            farFieldBounceIrr = ff.bounceIrr;
            farFieldWeight = ff.weight;
        }
    }
    if (resolve.padding != 0u) {
        if (!receivesGi) return float4(0.0, 0.0, 0.0, 1.0);
        if (resolve.padding == 2u) return float4(ww, ww, ww, 1.0);
        if (resolve.padding == 3u) return float4(ws, ws, ws, 1.0);
        // Spec 0358 / ADR 0392 D1: cold GI debug views (5=CascadeCoverage, 6=FarFieldSkyVis, 7=SurfelBentAo).
        if (resolve.padding == 5u) {
            if (ws >= 0.5) return float4(0.10, 0.90, 0.95, 1.0);
            if (ww > 0.05) {
                float3 biasedNear = worldPosition + normal * probeParamsBuf[0].biasAndTemporal.x +
                                    view * probeParamsBuf[0].biasAndTemporal.y;
                float4 orgSp = probeParamsBuf[0].gridOriginAndSpacing;
                float3 gcNear = (biasedNear - orgSp.xyz) / max(orgSp.w, 1e-4);
                float3 overNear = max(max(-gcNear, gcNear - float3(int3(probeParamsBuf[0].gridDimsAndTotal.xyz) - 1)),
                                      float3(0.0));
                float nearGeo = saturate(1.0 - max(max(overNear.x, max(overNear.y, overNear.z)) - 0.5, 0.0) / 1.5);
                return (nearGeo > 0.05) ? float4(0.15, 0.88, 0.25, 1.0) : float4(0.96, 0.80, 0.12, 1.0);
            }
            if (farFieldWeight > 0.05) return float4(0.88, 0.22, 0.92, 1.0);
            return float4(0.45, 0.06, 0.06, 1.0);
        }
        if (resolve.padding == 6u) {
            return ((probeParamsBuf[0].surfaceCacheInfo.w & kWorldProbeFlagHasFarField) != 0u)
                       ? float4(saturate(farFieldSkyVis), saturate(farFieldSpecVis), saturate(farFieldWeight), 1.0)
                       : float4(0.0, 0.0, 0.0, 1.0);
        }
        if (resolve.padding == 7u) {
            if (surfelBentWeight > 0.01) {
                float ao = saturate(surfelBentAo);
                return float4(lerp(float3(0.05, 0.10, 0.28), float3(ao, ao, ao), saturate(surfelBentWeight)), 1.0);
            }
            return float4(0.04, 0.07, 0.18, 1.0);
        }
        float3 respScale = diffuseColor / kRomaPi;
#if PROBE_ENVIRONMENT
        if (hasIbl) {
            float3 specAlbedoDbg = evaluatePbrSpecularAlbedo(f0, dfg, energyComp);
            float3 kdDbg = evaluatePbrDiffuseIblWeight(specAlbedoDbg, surface.metallic);
            float3 diffVisDbg = float3(surface.materialVisibility);
#if PROBE_SCREEN_AO
            if (baseClass == 2.0) {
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
#if PROBE_DIFFUSE_GI
        if (surfelBentWeight > 0.0 && surfelBentAo < 0.99) {
            float bendT = saturate(surfelBentWeight * (1.0 - surfelBentAo) * surface.roughness * 0.45);
            dominantDir = normalize(lerp(dominantDir, surfelBentNormal, bendT));
        }
#endif
        float3 prefiltered = environmentSampler.SampleLevel(dominantDir, lod).rgb;
        float3 specIbl = prefiltered * specAlbedo;
#if PROBE_DIFFUSE_GI
        float3 diffuseVis = float3(surface.materialVisibility);
        float specularVis = surface.materialVisibility;
        float combinedAoVis = 1.0;
#if PROBE_SCREEN_AO
        if (baseClass == 2.0) {
            float visibility = visibilitySampler.Load(address).r;
            combinedAoVis = lerp(1.0, visibility, ATLANTIS_SCREEN_AO_STRENGTH);
            diffuseVis = min(float3(surface.materialVisibility), evaluatePbrMultiBounceAo(combinedAoVis, surface.baseColor));
            specularVis = min(surface.materialVisibility, evaluatePbrSpecularOcclusion(ndotv, combinedAoVis, surface.roughness));
        }
#endif
        if (surfelBentWeight > 0.0 && surfelBentAo < 0.995) {
            float surfelDiffAo = lerp(1.0, surfelBentAo, surfelBentWeight * 0.55);
            diffuseVis = min(diffuseVis, evaluatePbrMultiBounceAo(surfelDiffAo, surface.baseColor)) * surfelBentDirMod;
            float surfelSpecAo = min(combinedAoVis, lerp(1.0, surfelBentAo, surfelBentWeight * 0.70));
            specularVis = min(specularVis, evaluatePbrSpecularOcclusion(ndotv, surfelSpecAo, surface.roughness));
        }
        float3 diffuseTerm = diffuseVis * diffuse;
        if (receivesGi) {
            float3 responseGi = (kd * surface.baseColor / kRomaPi) * diffuseVis * blendedIrr;
            float remW = 1.0 - totalGiWeight;
            if (remW > 1e-4 && farFieldWeight > 1e-4) {
                float3 ffDiffuse = diffuseTerm * lerp(1.0, farFieldSkyVis, farFieldWeight) +
                                   (kd * surface.baseColor / kRomaPi) * diffuseVis * (farFieldBounceIrr * farFieldWeight);
                diffuseTerm = responseGi + remW * ffDiffuse;
                specularVis *= lerp(1.0, farFieldSpecVis, remW * farFieldWeight);
            } else {
                diffuseTerm = responseGi + remW * diffuseTerm;
            }
        }
        accumulated += diffuseTerm + specularVis * specIbl;
#else
        float3 indirect = surface.materialVisibility * (diffuse + specIbl);
#if PROBE_SCREEN_AO
        if (baseClass == 2.0) {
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
        float surfelNoIblVis = (surfelBentWeight > 0.0 && surfelBentAo < 0.995)
                                   ? (lerp(1.0, surfelBentAo, surfelBentWeight * 0.55) * surfelBentDirMod)
                                   : 1.0;
        accumulated += (diffuseColor / kRomaPi) * (blendedIrr * surfelNoIblVis);
    }
#endif
#elif PROBE_DIFFUSE_GI
    if (receivesGi) {
        float surfelNoIblVis = (surfelBentWeight > 0.0 && surfelBentAo < 0.995)
                                   ? (lerp(1.0, surfelBentAo, surfelBentWeight * 0.55) * surfelBentDirMod)
                                   : 1.0;
        accumulated += (diffuseColor / kRomaPi) * (blendedIrr * surfelNoIblVis);
    }
#endif
    float3 color = accumulated + surface.emissive;
    if (camera.fog.density > 0.0) {
        float fog = heightFogAmount(worldPosition);
        float3 fogColor = applyFogSunInscattering(
            camera.fog.color, worldPosition, camera.cameraWorldPosition,
            camera.directionalLightCount, camera.directionalLights[0].direction,
            camera.directionalLights[0].color, camera.fog.sunInscatter);
#if PROBE_DIFFUSE_GI
        float3 fogSkyAmb = (resolve.blackSkyBackground == 0u)
                               ? (max(camera.irradianceSh[0].rgb * 0.282095, float3(0.0)) / kRomaPi)
                               : float3(0.0);
        fogColor = modulateFogColorWithWorldProbe(fogColor, float4(blendedIrr, totalGiWeight), fogSkyAmb);
#endif
        color = color * (1.0 - fog) + fogColor * fog;
    }
    return float4(color, 1.0);
}

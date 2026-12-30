// Plan 0029 Section P12 (ADR-0074 Section 5/6): pbr_ibl.slang's own
// exact twin, plus tangent-space normal mapping -- identical addition
// to pbr_direct_lit_normal_map.slang's own, just with the normal-map
// sampler at binding 5 (the next free binding after the four existing
// samplers) instead of binding 3.

#include "../common/local_light_spot.slang"
#include "../common/vegetation_wind.slang"
#include "../common/procedural_sky.slang"

struct Varying {
    float4 position : SV_Position;
    float3 worldPosition;
    float3 worldNormal;
    float2 uv;
    float3 worldTangent;
    float tangentHandedness;
};

struct DirectionalLightGpu {
    float3 direction;
    float shadowPcf;
    float3 color;
    float intensity;
};

struct PointLightGpu {
    float3 position;
    float range;
    float3 color;
    float intensity;
};

// Plan 0043 Milestone 2 (Spec 0043 R4, ADR-0091 Decision 3): the camera
// uniform's last region, mirroring scene_extraction.h's FogData --
// density shares color's 16-byte slot; 32 bytes at offset 2512.
struct FogData {
    float3 color;
    float density;
    float height;
    float heightFalloff;
    float maxOpacity;
    float sunInscatter;
};

struct CameraUniform {
    float4x4 view;
    float4x4 projection;
    uint directionalLightCount;
    uint pointLightCount;
    uint2 _pad1;
    DirectionalLightGpu directionalLights[1];
    // Plan 0040 (ADR-0088): 4 -> 64 point lights (kMaxPointLights); every
    // offset after this array moves +1920 bytes (cameraWorldPosition
    // 304 -> 2224, light-space pair 464 -> 2384, block 592 -> 2512).
    PointLightGpu pointLights[64];
    float3 cameraWorldPosition;
    float _pad2;
    float4 irradianceSh[9];
    float4x4 lightSpaceView;
    float4x4 lightSpaceProjection;
    // Plan 0043: density 0 means fog off (every writer writes this tail).
    FogData fog;
    // Plan 0061 Stage 2 (ADR-0122 D2): the cluster light masks after FogData, mirroring
    // scene_extraction.h's ClusterLightData -- cluster c's 64-bit mask is clusterMasks[c / 2].xy
    // (c even) or .zw (c odd); grid 12x7x16 = 1344 clusters, 672 uint4.
    uint4 clusterGrid;
    float4 clusterSlicing;
    uint4 clusterMasks[672];
    float4x4 shadowCascadeViewProjection[4];
    float4 shadowCascadeSplits;
    float4 shadowCascadeTexelWorldSize;
    float4 shadowCascadeDepthSpan;
    float4 shadowCascadeParams;
    SpotConeGpu spotCones[64];
    VegetationWindData vegetationWind;
    SkyAtmosphereData skyAtmosphere;
#ifdef ATLANTIS_PLANAR_REFLECTION
    float4 planarScreenToUv;
#endif
};

[[vk::binding(0, 0)]]
ConstantBuffer<CameraUniform> camera;

struct PushConstants {
    float4x4 objectToWorld;
    float4 baseColorFactor;
    float metallicFactor;
    float roughnessFactor;
    float _pad;
    float mirrorBackfaceNormal;
    // Plan 0041 Milestone 2 (Spec 0041 R5): last field, as in the C++ struct.
    float3 emissiveFactor;
    // Plan 0042 Milestone 2 (Spec 0042 R6): the C++ struct's former tail pad.
    float alphaCutoff;
    // Spec 0289 / ADR 0326 D3: per-mesh vegetation wind tail (112 -> 128 B).
    float windAmplitude;
    float windHeightAnchor;
    float windFrequency;
    float _windPad;
};

[[vk::push_constant]]
ConstantBuffer<PushConstants> pushConstants;

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float2 uv;
    [[vk::location(2)]] float3 normal;
    [[vk::location(3)]] float4 tangent;
};

[[vk::binding(1, 0)]]
Sampler2D baseColorSampler;

[[vk::binding(2, 0)]]
SamplerCube environmentSampler;

[[vk::binding(3, 0)]]
Sampler2D dfgLutSampler;

[[vk::binding(4, 0)]]
Sampler2D shadowMapSampler;

// Plan 0029 Section P12 (ADR-0074 Section 5): the normal map, at the
// next free binding after the four existing samplers.
[[vk::binding(5, 0)]]
Sampler2D normalMapSampler;

// Plan 0046 Milestone 1 (ADR-0096): the emissive texture, always bound
// (the Runtime's 1x1 white default when the material names none), at the
// next free binding; sampled through the base-colour sampler state.
[[vk::binding(6, 0)]]
Sampler2D emissiveSampler;

#ifdef ATLANTIS_OCCLUSION
#ifdef ATLANTIS_METALLIC_ROUGHNESS
[[vk::binding(7, 0)]]
Sampler2D<float4> metallicRoughnessSampler;
[[vk::binding(8, 0)]]
#else
[[vk::binding(7, 0)]]
#endif
Sampler2D<float4> occlusionSampler;
#endif

#if defined(ATLANTIS_LOCAL_SHADOW) || defined(ATLANTIS_PLANAR_REFLECTION)
#if defined(ATLANTIS_OCCLUSION) && defined(ATLANTIS_METALLIC_ROUGHNESS)
#define ATLANTIS_LOCAL_SHADOW_BINDING 9
#elif defined(ATLANTIS_OCCLUSION)
#define ATLANTIS_LOCAL_SHADOW_BINDING 8
#else
#define ATLANTIS_LOCAL_SHADOW_BINDING 7
#endif
#ifdef ATLANTIS_LOCAL_SHADOW
#include "../common/local_shadow.slang"
#else
#include "../common/planar_reflection.slang"
#endif
#endif

// Spec 0197 / ADR 0238 D1: specialization constant replacing the 46
// without_specular_* compile-time shader pairs.
[[vk::constant_id(0)]] const bool kOmitEnvironmentSpecular = false;
[[vk::constant_id(1)]] const bool kPremultiplyDiffuseAlpha = false;

static const float kPointLightDistanceEpsilon = 1e-4;
#if defined(ATLANTIS_SCREEN_AO)
#if defined(ATLANTIS_METALLIC_ROUGHNESS)
#define ATLANTIS_AO_MR_TEXTURES 1
#else
#define ATLANTIS_AO_MR_TEXTURES 0
#endif
#if defined(ATLANTIS_OCCLUSION)
#define ATLANTIS_AO_MATERIAL_TEXTURES 1
#else
#define ATLANTIS_AO_MATERIAL_TEXTURES 0
#endif
#if defined(ATLANTIS_LOCAL_SHADOW)
#define ATLANTIS_AO_SHADOW_TEXTURES 1
#else
#define ATLANTIS_AO_SHADOW_TEXTURES 0
#endif
[[vk::binding(7 + ATLANTIS_AO_MR_TEXTURES + ATLANTIS_AO_MATERIAL_TEXTURES + ATLANTIS_AO_SHADOW_TEXTURES, 0)]]
Sampler2D<float4> screenAoSampler;
#endif

#include "../common/pbr_surface.slang"
#ifdef ATLANTIS_TRANSPARENT_GI
#include "../diffuse_gi/roma_common.slang"
[[vk::binding(10, 0)]]
StructuredBuffer<WorldProbeParams> probeParamsBuf;
[[vk::binding(11, 0)]]
StructuredBuffer<WorldProbeSlot> probeSlots;
#endif
static const float kSpecularMipCount = 9.0;

// BEGIN cofactorNormal -- ADR-0134 D1 (Spec 0067 R1). Byte-identical in all
// eleven lit vertex shaders, held to tests/renderer/cofactor_normal_reference.slang
// by tests/renderer/cofactor_normal_tests.cpp; change all twelve together.
// The normal's direction under any invertible world 3x3 M is
// sign(det M) * cof(M) * n, where cof(M) = [c1 x c2 | c2 x c0 | c0 x c1] =
// det(M) * transpose(inverse(M)) for M's columns c0, c1, c2. For a conformal
// M (rotation times uniform scale) it has the direction of M * n.
float3 cofactorNormal(float4x4 objectToWorld, float3 n) {
    float3x3 columns = transpose((float3x3)objectToWorld);
    float3 c0 = columns[0];
    float3 c1 = columns[1];
    float3 c2 = columns[2];
    float3 c1xc2 = cross(c1, c2);
    float3 normal = c1xc2 * n.x + cross(c2, c0) * n.y + cross(c0, c1) * n.z;
    return dot(c0, c1xc2) < 0.0 ? -normal : normal;
}
// END cofactorNormal

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    float4 worldPos4 = mul(pushConstants.objectToWorld, float4(input.position, 1.0));
    float3 rootWorld = mul(pushConstants.objectToWorld, float4(0.0, 0.0, 0.0, 1.0)).xyz;
    worldPos4.xyz = applyVegetationWind(worldPos4.xyz, input.position, rootWorld, camera.vegetationWind,
                                        pushConstants.windAmplitude, pushConstants.windHeightAnchor,
                                        pushConstants.windFrequency);
    output.position = mul(camera.projection, mul(camera.view, worldPos4));
    output.worldPosition = worldPos4.xyz;
    output.worldNormal = cofactorNormal(pushConstants.objectToWorld, input.normal);
    output.uv = input.uv;
    output.worldTangent = mul((float3x3)pushConstants.objectToWorld, input.tangent.xyz);
    output.tangentHandedness = input.tangent.w;
    return output;
}

#include "../common/directional_shadow.slang"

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

// Plan 0043 Milestone 2 (Spec 0043 R1, ADR-0091 Decision 2): analytic
// exponential height fog. Duplicated verbatim in all ten PBR shaders
// (ruling Q5) and mirrored by tests/image_regression/support/
// fog_reference.h, which the GPU tests check these shaders against.
// Below kFogSeriesThreshold, g(x) = (1 - e^-x) / x uses its Taylor
// series: the closed form cancels near 0 and is 0/0 at 0 (Plan 0043 P6).
static const float kFogSeriesThreshold = 1e-3;

float fogHeightIntegral(float x) {
    if (abs(x) < kFogSeriesThreshold) {
        return 1.0 - x / 2.0 + x * x / 6.0;
    }
    return (1.0 - exp(-x)) / x;
}

// tau = density * d * e^(-heightFalloff * h) * g(heightFalloff * dy);
// f = min(1 - e^-tau, maxOpacity); rgb = lit * (1 - f) + color * f.
float heightFogAmount(float3 worldPosition) {
    float3 toPoint = worldPosition - camera.cameraWorldPosition;
    float h = camera.cameraWorldPosition.y - camera.fog.height;
    float tau = camera.fog.density * length(toPoint) * exp(-camera.fog.heightFalloff * h) *
                fogHeightIntegral(camera.fog.heightFalloff * toPoint.y);
    float f = min(1.0 - exp(-tau), camera.fog.maxOpacity);
    return f;
}

// Plan 0061 Stage 2 (Spec 0061 Revision 1 S2-R4, ADR-0122 D3): the cluster of
// a world position, from the frame's own view and projection (extent-
// independent). Integer clamps keep the index in range for any input,
// including a helper lane's extrapolated position.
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

#include "../common/diffuse_gi_output.slang"

[shader("fragment")]
ATLANTIS_GI_FRAGMENT fragmentMain(Varying input, bool frontFacing : SV_IsFrontFace) ATLANTIS_GI_TARGET {
    float4 texColor = baseColorSampler.Sample(input.uv);
    PbrSurface surface;
    float4 base = evaluatePbrBaseColor(texColor, pushConstants.baseColorFactor);
    surface.baseColor = base.rgb;
    surface.coverageAlpha = base.a;
    // Plan 0042 Milestone 2 (Spec 0042 R6): alpha test, before any lighting
    // work. The cutoff is 0 unless the material is Mask, and alpha >= 0,
    // so Opaque/Blend materials never discard.
    if (surface.coverageAlpha < pushConstants.alphaCutoff) discard;
    float3 dWorldDx = ddx(input.worldPosition);
    float3 dWorldDy = ddy(input.worldPosition);

    float2 factors = evaluatePbrFactors(pushConstants.metallicFactor, pushConstants.roughnessFactor);
    surface.metallic = factors.x;
    surface.roughness = factors.y;
  #ifdef ATLANTIS_METALLIC_ROUGHNESS
    float4 packed = metallicRoughnessSampler.Sample(input.uv);
    surface.metallic *= packed.b;
    surface.roughness *= packed.g;
#endif
    float alpha = max(surface.roughness * surface.roughness, kMinAlpha);
    float3 F0 = lerp(float3(0.04, 0.04, 0.04), surface.baseColor, surface.metallic);
    float3 diffuseColor = surface.baseColor * (1.0 - surface.metallic);

    // Plan 0029 Section P12 (ADR-0074 Section 5/6): the identical
    // fragment-stage TBN reconstruction pbr_direct_lit_normal_map.slang
    // uses -- N (not N_geo) is then used everywhere N already appears
    // below, including the IBL terms.
    float3 N_geo = normalize(input.worldNormal);
    float3 T = normalize(input.worldTangent - N_geo * dot(N_geo, input.worldTangent));
    float3 B = cross(N_geo, T) * input.tangentHandedness;
    float3 texelN = normalMapSampler.Sample(input.uv).rgb * 2.0 - 1.0;
    // Build B before mirroring so tangent-plane details keep their orientation.
    bool mirror = !frontFacing && pushConstants.mirrorBackfaceNormal == 1.0;
    surface.normal = evaluatePbrNormal(texelN, T, B, mirror ? -N_geo : N_geo);
    float3 N = surface.normal;

    surface.materialVisibility = 1.0;
    surface.emissive = float3(0.0);
    float3 V = normalize(camera.cameraWorldPosition - input.worldPosition);
    float NdotV = max(dot(N, V), kMinDot);
    float2 dfg = dfgLutSampler.SampleLevel(float2(NdotV, surface.roughness), 0.0).rg;
    float3 energyComp = evaluatePbrSpecularEnergyCompensation(F0, dfg);
    float3 accumulated = float3(0.0, 0.0, 0.0);
    float3 premultDiffuse = float3(0.0, 0.0, 0.0);

    for (uint i = 0; i < camera.directionalLightCount; ++i) {
        float3 L = -camera.directionalLights[i].direction;
        float NdotL = max(dot(N, L), 0.0);
        if (NdotL > 0.0) {
            float3 radiance = camera.directionalLights[i].color * camera.directionalLights[i].intensity;
            PbrDirectTerms brdfTerms =
                evaluatePbrDirectSplit(surface, V, L, NdotL, alpha, F0, diffuseColor, energyComp);
            float3 brdf = brdfTerms.diffuse + brdfTerms.specular;

            float shadowFactor = computeShadowFactor(input.worldPosition, N, NdotL, dWorldDx, dWorldDy);
            accumulated += shadowFactor * brdf * radiance * NdotL;
            if (kPremultiplyDiffuseAlpha) {
                premultDiffuse += shadowFactor * brdfTerms.diffuse * radiance * NdotL;
            }
        }
    }

    // Plan 0061 Stage 2 (ADR-0122 D3): only the lights that may reach this fragment's cluster, in
    // ascending index (low word, then high word, low bit first); the body is Stage 1's, unchanged.
    uint clusterIndex = computeClusterIndex(input.worldPosition);
    uint4 clusterMaskPair = camera.clusterMasks[clusterIndex >> 1];
    uint2 pointLightMask = (clusterIndex & 1u) != 0u ? clusterMaskPair.zw : clusterMaskPair.xy;
    for (uint maskWord = 0; maskWord < 2; ++maskWord) {
        uint maskBits = maskWord == 0 ? pointLightMask.x : pointLightMask.y;
        while (maskBits != 0u) {
            uint j = maskWord * 32u + firstbitlow(maskBits);
            maskBits &= maskBits - 1u;
            float3 toLight = camera.pointLights[j].position - input.worldPosition;
            float dist = max(length(toLight), kPointLightDistanceEpsilon);
            float3 L = toLight / dist;
            float NdotL = max(dot(N, L), 0.0);
            float atten = clamp(1.0 - dist / camera.pointLights[j].range, 0.0, 1.0);
            if (camera.spotCones[j].packedCones != 0u) {
                atten *= evaluateSpotAttenuation(camera.spotCones[j], L);
            }
            // Plan 0061 M3 (Spec 0061 R3, ADR-0121 D1): the BRDF only where atten > 0 --
            // a skipped light's term would be exactly +0, so the sum is bit-identical.
            if (NdotL > 0.0 && atten > 0.0) {
                #ifdef ATLANTIS_LOCAL_SHADOW
                atten *= pointShadowVisibility(camera._pad1.x, j, -toLight, N, camera.pointLights[j].range, NdotL);
                #endif
                float3 radiance = camera.pointLights[j].color * camera.pointLights[j].intensity * atten;
                PbrDirectTerms brdfTerms =
                    evaluatePbrDirectSplit(surface, V, L, NdotL, alpha, F0, diffuseColor, energyComp);
                float3 brdf = brdfTerms.diffuse + brdfTerms.specular;

                accumulated += brdf * radiance * NdotL;
                if (kPremultiplyDiffuseAlpha) {
                    premultDiffuse += brdfTerms.diffuse * radiance * NdotL;
                }
            }
        }
    }

    float3 specAlbedo = evaluatePbrSpecularAlbedo(F0, dfg, energyComp);
    float3 kD = evaluatePbrDiffuseIblWeight(specAlbedo, surface.metallic);
    float3 irradiance = max(evaluateIrradianceSH(N), float3(0.0, 0.0, 0.0));
    float3 diffuseIbl = kD * surface.baseColor * irradiance / kPi;
#ifdef ATLANTIS_TRANSPARENT_GI
    float4 worldDiff = evaluateWorldProbeDualCascade(probeParamsBuf, probeSlots, input.worldPosition, N, V);
    float3 diffuseGi = kD * surface.baseColor * worldDiff.rgb / kPi;
    float ffSpecVis = 1.0;
    float ffRemW = 1.0 - saturate(worldDiff.a);
    float ffSkyVis = 1.0;
    float ffRawSpecVis = 1.0;
    float ffWeight = 0.0;
    float3 ffBounceIrr = float3(0.0);
#if !defined(ATLANTIS_SSGI)
    uint fwdDebug = (probeParamsBuf[0].surfaceCacheInfo.w >> 5u) & 7u;
    bool needFf = (ffRemW > 1e-4) || (fwdDebug == 6u);
#else
    bool needFf = (ffRemW > 1e-4);
#endif
    if (needFf && (probeParamsBuf[0].surfaceCacheInfo.w & kWorldProbeFlagHasFarField) != 0u) {
        FarFieldSkyGiSample ff = evaluateFarFieldSkyGi(probeParamsBuf, probeSlots, input.worldPosition, N, false);
        ffSkyVis = ff.skyVis;
        ffRawSpecVis = ff.specSkyVis;
        ffWeight = ff.weight;
        ffBounceIrr = ff.bounceIrr;
        if (ffRemW > 1e-4) {
            float3 ffBase = diffuseIbl * lerp(1.0, ff.skyVis, ff.weight) +
                            kD * surface.baseColor * (ff.bounceIrr * ff.weight) / kPi;
            diffuseIbl = diffuseGi * saturate(worldDiff.a) + ffBase * ffRemW;
            ffSpecVis = lerp(1.0, ff.specSkyVis, ffRemW * ff.weight);
        } else {
            diffuseIbl = lerp(diffuseIbl, diffuseGi, saturate(worldDiff.a));
        }
    } else {
        diffuseIbl = lerp(diffuseIbl, diffuseGi, saturate(worldDiff.a));
    }
#if !defined(ATLANTIS_SSGI)
    if (fwdDebug != 0u) {
        float3 dbg = float3(0.0);
        if (fwdDebug == 1u) {
            float3 ffBounce = kD * surface.baseColor * (ffBounceIrr * ffWeight) / kPi;
            dbg = max(diffuseGi * saturate(worldDiff.a) + ffBounce * ffRemW, float3(0.0));
        } else if (fwdDebug == 2u) {
            float w = saturate(worldDiff.a);
            dbg = float3(w, w, w);
        } else if (fwdDebug == 5u) {
            if (worldDiff.a > 0.05) {
                dbg = float3(0.15, 0.88, 0.25);
            } else if (ffWeight > 0.05) {
                dbg = float3(0.88, 0.22, 0.92);
            } else {
                dbg = float3(0.45, 0.06, 0.06);
            }
        } else if (fwdDebug == 6u && (probeParamsBuf[0].surfaceCacheInfo.w & kWorldProbeFlagHasFarField) != 0u) {
            dbg = float3(saturate(ffSkyVis), saturate(ffRawSpecVis), saturate(ffWeight));
        }
        return float4(dbg, surface.coverageAlpha);
    }
#endif
#endif
    float3 specularIbl = float3(0.0, 0.0, 0.0);
    if (!kOmitEnvironmentSpecular) {
        float3 dominantDir = evaluatePbrSpecularDominantDirection(N, V, surface.roughness);
        float lod = evaluatePbrEnvironmentMipLevel(surface.roughness, kSpecularMipCount - 1.0);
        float3 prefiltered = environmentSampler.SampleLevel(dominantDir, lod).rgb;
#ifdef ATLANTIS_PLANAR_REFLECTION
        prefiltered = planarReflection(input.position.xy, prefiltered);
#elif defined(ATLANTIS_TRANSPARENT_GI)
        float localOcc = 0.0;
        float4 worldRefl = evaluateWorldProbeDualCascadeReflection(
            probeParamsBuf, probeSlots, input.worldPosition, N, dominantDir, V, localOcc);
        prefiltered = lerp(prefiltered * ffSpecVis, worldRefl.rgb, saturate(localOcc));
#endif
        specularIbl = prefiltered * specAlbedo;
    }
#if defined(ATLANTIS_SCREEN_AO)
#ifdef ATLANTIS_OCCLUSION
    surface.materialVisibility = occlusionSampler.Sample(input.uv).r;
#else
    surface.materialVisibility = 1.0;
#endif
    uint width, height;
    screenAoSampler.GetDimensions(width, height);
    float visibility = screenAoSampler.SampleLevel(input.position.xy / float2(width, height), 0).r;
    float aoVis = lerp(1.0, visibility, ATLANTIS_SCREEN_AO_STRENGTH);
    float3 diffuseVisibility =
        min(float3(surface.materialVisibility), evaluatePbrMultiBounceAo(aoVis, surface.baseColor));
    float specularVisibility =
        min(surface.materialVisibility, evaluatePbrSpecularOcclusion(NdotV, aoVis, surface.roughness));
    accumulated += diffuseVisibility * diffuseIbl + specularVisibility * specularIbl;
    if (kPremultiplyDiffuseAlpha) {
        premultDiffuse += diffuseVisibility * diffuseIbl;
    }
#else
#ifdef ATLANTIS_OCCLUSION
    surface.materialVisibility = occlusionSampler.Sample(input.uv).r;
    float3 diffuseVisibility = float3(surface.materialVisibility);
    accumulated += surface.materialVisibility * (diffuseIbl + specularIbl);
    if (kPremultiplyDiffuseAlpha) {
        premultDiffuse += surface.materialVisibility * diffuseIbl;
    }
#else
    const float3 diffuseVisibility = float3(surface.materialVisibility);
    accumulated += diffuseIbl + specularIbl;
    if (kPremultiplyDiffuseAlpha) {
        premultDiffuse += diffuseIbl;
    }
#endif
#endif

    // Plan 0041 Milestone 2 (Spec 0041 R6, ADR-0089 Decision 3): self-lit
    // colour, added after every lighting term and before the output
    // transform. Plan 0043 (Spec 0043 R2-R3): height fog is the one term
    // after it, on RGB only, behind a dynamically uniform branch rather
    // than a zero multiply -- density 0 must skip the exp()s entirely
    // (0 * inf would be NaN), so fog off is the unfogged value bit for bit.
    // Plan 0046 Milestone 1 (ADR-0096): the factor scaled by the emissive
    // texture -- white x factor is the factor exactly.
    surface.emissive = evaluatePbrEmission(pushConstants.emissiveFactor, emissiveSampler.Sample(input.uv).rgb);
    float3 color = accumulated + surface.emissive;
    if (kPremultiplyDiffuseAlpha) {
        color -= premultDiffuse * (1.0 - surface.coverageAlpha);
    }
    float fog = 0.0;
    if (camera.fog.density > 0.0) {
        fog = heightFogAmount(input.worldPosition);
        float scatter = kPremultiplyDiffuseAlpha ? surface.coverageAlpha : 1.0;
        float3 fogColor = camera.fog.color;
#ifdef ATLANTIS_TRANSPARENT_GI
        float3 fogSkyAmb = max(camera.irradianceSh[0].rgb * 0.282095, float3(0.0)) / kRomaPi;
        fogColor = modulateFogColorWithWorldProbe(fogColor, worldDiff, fogSkyAmb);
#endif
        color = color * (1.0 - fog) + fogColor * (fog * scatter);
        if (camera.fog.sunInscatter > 0.0) {
            color += evaluateFogSunInscatterDelta(
                         input.worldPosition, camera.cameraWorldPosition,
                         camera.directionalLightCount, camera.directionalLights[0].direction,
                         camera.directionalLights[0].color, camera.fog.sunInscatter) *
                     (fog * scatter);
        }
    }
#if defined(ATLANTIS_SSGI)
    float depth = -mul(camera.view, float4(input.worldPosition, 1.0)).z;
    return diffuseGiOutput(float4(color, surface.coverageAlpha), diffuseVisibility * kD * surface.baseColor / kPi,
                           diffuseVisibility * diffuseIbl, depth, surface.metallic, surface.roughness, 1.0 - fog);
#else
    return float4(color, surface.coverageAlpha);
#endif
}

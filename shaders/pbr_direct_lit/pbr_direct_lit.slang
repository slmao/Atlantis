// Plan 0023 Milestone 4 (ADR-0067 D-1/D-2, ADR-0062's own Accepted
// Amendment): a metallic-roughness Cook-Torrance BRDF (Lambertian
// diffuse + GGX/Smith-Schlick specular) for Directional and Point
// lights, sharing lit_textured.slang's own vertex-input shape and one
// combined-image-sampler binding. The CameraUniform layout below
// mirrors Milestone 2's own real C++ field-for-field, offset-for-offset
// (CameraMatrices unchanged, FrameLightingData unchanged,
// CameraWorldPositionData appended at the tail, offset 304) --
// Milestone 7's own real Slang reflection cross-check is the actual
// verification of that claim, not this comment alone. PushConstants
// mirrors PbrPushConstants (Milestone 3) exactly.
//
// Plan 0024 Milestone 4 (ADR-0068 D-7): the former "final clamp is the
// only transformation" output contract no longer applies to this
// shader -- its own final clamp is removed; fragmentMain() now returns
// scene-referred linear HDR, written into a caller-owned HdrColorTarget
// instead of the final presentable target. Tone-mapping and the
// display transfer function now happen once, downstream, in the new
// output-transform pass -- see shaders/output_transform_unorm/ and
// shaders/output_transform_srgb/.

#include "../common/local_light_spot.slang"
#include "../common/vegetation_wind.slang"
#include "../common/procedural_sky.slang"

struct Varying {
    float4 position : SV_Position;
    float3 worldPosition;
    float3 worldNormal;
    float2 uv;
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
    // ADR-0062's own Accepted Amendment (Milestone 2): tail-only,
    // appended after the unchanged 304-byte Camera+Lighting region.
    // Explicit tail pad, matching CameraWorldPositionData's own C++
    // _pad convention -- not compiler-implicit.
    float3 cameraWorldPosition;
    float _pad2;
    // Plan 0027 Milestone 5 (ADR-0072 D-6): this shader stops at byte
    // 320 -- pbr_ibl.slang's own irradianceSh[9] reaches byte 464
    // instead. This explicit, named 144-byte pad (matching this
    // codebase's own "explicit padding, never implicit" discipline)
    // keeps the light-space tail below at the identical 464-byte offset
    // in both shaders, rather than two diverging ones.
    float4 _shadowPad[9];
    // The one directional light's own light-space view/projection pair
    // -- identity when directionalLightCount == 0 (Runtime's own
    // sentinel, never read in that case since the loop below never
    // executes).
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
};

[[vk::binding(1, 0)]]
Sampler2D baseColorSampler;

// Plan 0027 Milestone 5 (ADR-0072 D-5/D-7): the shadow map, at the next
// free binding after the one existing sampler.
[[vk::binding(2, 0)]]
Sampler2D shadowMapSampler;

// Plan 0046 Milestone 1 (ADR-0096): the emissive texture, always bound
// (the Runtime's 1x1 white default when the material names none), at the
// next free binding; sampled through the base-colour sampler state.
[[vk::binding(3, 0)]]
Sampler2D emissiveSampler;

#ifdef ATLANTIS_METALLIC_ROUGHNESS
[[vk::binding(4, 0)]]
Sampler2D metallicRoughnessSampler;
#endif

// Spec 0019 D6's own precedent, reused verbatim for the point-light
// distance floor. ADR-0067 D-1/D-2's own new constants for the BRDF
// itself.
#if defined(ATLANTIS_LOCAL_SHADOW) || defined(ATLANTIS_PLANAR_REFLECTION)
#ifdef ATLANTIS_METALLIC_ROUGHNESS
#define ATLANTIS_LOCAL_SHADOW_BINDING 5
#else
#define ATLANTIS_LOCAL_SHADOW_BINDING 4
#endif
#ifdef ATLANTIS_LOCAL_SHADOW
#include "../common/local_shadow.slang"
#else
#include "../common/planar_reflection.slang"
#endif
#endif

static const float kPointLightDistanceEpsilon = 1e-4;
[[vk::constant_id(1)]] const bool kPremultiplyDiffuseAlpha = false;
#include "../common/pbr_surface.slang"
#ifdef ATLANTIS_TRANSPARENT_GI
#include "../diffuse_gi/roma_common.slang"
[[vk::binding(10, 0)]]
StructuredBuffer<WorldProbeParams> probeParamsBuf;
[[vk::binding(11, 0)]]
StructuredBuffer<WorldProbeSlot> probeSlots;
#endif

#include "../common/directional_shadow.slang"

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
    // ADR-0134 D1 (Spec 0067; superseding Spec 0019 D7): the normal by
    // the object-to-world 3x3's cofactor, correct for any invertible
    // world matrix.
    output.worldNormal = cofactorNormal(pushConstants.objectToWorld, input.normal);
    output.uv = input.uv;
    return output;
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
    // Rgba8Srgb source, hardware-decoded to linear at sample time
    // (ADR-0066) -- baseColorFactor is itself an already-linear
    // authoring-time multiplier (Spec 0023/ADR-0066), so this product
    // is linear-space throughout, matching every other MaterialKind's
    // own lighting math in this engine.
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
    const float2 packedFactors = metallicRoughnessSampler.Sample(input.uv).gb;
    surface.roughness *= packedFactors.x;
    surface.metallic *= packedFactors.y;
#endif
    float alpha = max(surface.roughness * surface.roughness, kMinAlpha);
    float3 F0 = lerp(float3(0.04, 0.04, 0.04), surface.baseColor, surface.metallic);
    float3 diffuseColor = surface.baseColor * (1.0 - surface.metallic);

    float3 N_geo = normalize(input.worldNormal);
    if (!frontFacing && pushConstants.mirrorBackfaceNormal == 1.0) N_geo = -N_geo;
    surface.normal = N_geo;
    float3 N = surface.normal;
    surface.materialVisibility = 1.0;
    surface.emissive = float3(0.0);
    float3 V = normalize(camera.cameraWorldPosition - input.worldPosition);
    float3 accumulated = float3(0.0, 0.0, 0.0);  // no ambient term, matching every other MaterialKind
    float3 premultDiffuse = float3(0.0, 0.0, 0.0);

    for (uint i = 0; i < camera.directionalLightCount; ++i) {
        float3 L = -camera.directionalLights[i].direction;
        float NdotL = max(dot(N, L), 0.0);
        if (NdotL > 0.0) {
            float3 radiance = camera.directionalLights[i].color * camera.directionalLights[i].intensity;
            PbrDirectTerms brdfTerms =
                evaluatePbrDirectSplit(surface, V, L, NdotL, alpha, F0, diffuseColor, float3(1.0));
            float3 brdf = brdfTerms.diffuse + brdfTerms.specular;

            // Plan 0027 Milestone 5 (ADR-0072 D-5): multiplies only this
            // loop's own accumulated contribution -- the point-light
            // loop below is untouched.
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
            // Spec 0019 D6's own precedent, reused verbatim: explicitly
            // non-physical, linear falloff -- zero at range, one at
            // dist == 0.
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
                    evaluatePbrDirectSplit(surface, V, L, NdotL, alpha, F0, diffuseColor, float3(1.0));
                float3 brdf = brdfTerms.diffuse + brdfTerms.specular;

                accumulated += brdf * radiance * NdotL;
                if (kPremultiplyDiffuseAlpha) {
                    premultDiffuse += brdfTerms.diffuse * radiance * NdotL;
                }
            }
        }
    }

    // Plan 0024 Milestone 4 (ADR-0068 D-7): the former "one and only
    // clamp, applied here" is removed -- this shader's own output is
    // now scene-referred linear HDR, written into a caller-owned
    // HdrColorTarget (Rgba16Float) instead of the final presentable
    // target. Clamping to [0,1] here would defeat the entire purpose of
    // the HDR intermediate: a bright highlight above 1.0 must survive
    // to reach the output-transform pass's own tone-mapping curve, not
    // be pre-clipped away. No other line in this function changes.
    // Plan 0041 Milestone 2 (Spec 0041 R6, ADR-0089 Decision 3): self-lit
    // colour, added after every lighting term and before the output
    // transform. Plan 0043 (Spec 0043 R2-R3): height fog is the one term
    // after it, on RGB only, behind a dynamically uniform branch rather
    // than a zero multiply -- density 0 must skip the exp()s entirely
    // (0 * inf would be NaN), so fog off is the unfogged value bit for bit.
    // Plan 0046 Milestone 1 (ADR-0096): the factor scaled by the emissive
    // texture -- white x factor is the factor exactly.
#ifdef ATLANTIS_PLANAR_REFLECTION
    float NoV = saturate(dot(N, V));
    float3 fresnel = F0 + (1.0 - F0) * pow(1.0 - NoV, 5.0);
    accumulated += planarReflection(input.position.xy, float3(0.0)) * fresnel;
#elif defined(ATLANTIS_TRANSPARENT_GI)
    float4 worldDiff = evaluateWorldProbeDualCascade(probeParamsBuf, probeSlots, input.worldPosition, N, V);
    float3 diffuseGi = (diffuseColor / kPi) * (worldDiff.rgb * saturate(worldDiff.a));
    accumulated += diffuseGi;
    if (kPremultiplyDiffuseAlpha) {
        premultDiffuse += diffuseGi;
    }
#endif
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
        fogColor = modulateFogColorWithWorldProbe(fogColor, worldDiff, float3(0.0));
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
    return diffuseGiOutput(float4(color, surface.coverageAlpha), diffuseColor / kPi,
                           float3(0.0), depth, surface.metallic, surface.roughness, 1.0 - fog);
#else
    return float4(color, surface.coverageAlpha);
#endif
}

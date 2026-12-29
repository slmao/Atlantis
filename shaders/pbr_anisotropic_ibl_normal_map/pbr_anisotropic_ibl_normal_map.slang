// Plan 0035 Milestone 4 (ADR-0081/Spec 0035 Requirement 3): PbrAnisotropic,
// IBL + normal-map variant -- pbr_anisotropic_ibl.slang's own exact
// twin, plus tangent-space normal mapping (mirrors
// pbr_ibl_normal_map.slang's own identical addition over pbr_ibl.slang).
// The perturbed normal N (not the unperturbed geometric normal) is used
// for both the base diffuse/IBL terms AND the anisotropic bent-normal
// computation -- unlike PbrClearcoat's own normal-map variant (whose
// separate coat lobe deliberately keeps reflecting about the geometric
// normal), anisotropy describes this same surface's own microstructure,
// coexisting with whatever normal-map detail is also present, matching
// PbrSheen's own identical "same surface, not an independent layer"
// reasoning (pbr_sheen_ibl_normal_map.slang's own top comment). The
// tangent/bitangent frame used for rotation and bending is built from
// the GEOMETRIC tangent (T/B, before normal-map perturbation) exactly
// like pbr_ibl_normal_map.slang's own TBN reconstruction -- normal
// mapping perturbs the shading normal, never the tangent direction
// itself.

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
#include "../common/aerial_fog.slang"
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
};

[[vk::binding(0, 0)]]
ConstantBuffer<CameraUniform> camera;

struct PushConstants {
    float4x4 objectToWorld;
    float4 baseColorFactor;
    float metallicFactor;
    float roughnessFactor;
    float anisotropyFactor;
    float anisotropyRotation;
    // Plan 0041 Milestone 2 (Spec 0041 R5): last field, as in the C++ struct.
    float3 emissiveFactor;
    // Plan 0042 Milestone 2 (Spec 0042 R6): the C++ struct's former tail pad.
    float alphaCutoff;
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

// Plan 0035 Milestone 4 (ADR-0081): the normal map, at the next free
// binding (4) -- mirrors pbr_clearcoat_ibl_normal_map.slang/
// pbr_sheen_ibl_normal_map.slang's own identical binding-4 placement.
[[vk::binding(4, 0)]]
Sampler2D normalMapSampler;

// Plan 0046 Milestone 1 (ADR-0096): the emissive texture, always bound
// (the Runtime's 1x1 white default when the material names none), at the
// next free binding; sampled through the base-colour sampler state.
[[vk::binding(5, 0)]]
Sampler2D emissiveSampler;

static const float kPi = 3.14159265358979323846;
static const float kMinDot = 1e-4;
static const float kSpecularMipCount = 9.0;
static const float kMinAlpha = 0.001;
[[vk::constant_id(1)]] const bool kPremultiplyDiffuseAlpha = false;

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
    output.position = mul(camera.projection, mul(camera.view, worldPos4));
    output.worldPosition = worldPos4.xyz;
    output.worldNormal = cofactorNormal(pushConstants.objectToWorld, input.normal);
    output.uv = input.uv;
    output.worldTangent = mul((float3x3)pushConstants.objectToWorld, input.tangent.xyz);
    output.tangentHandedness = input.tangent.w;
    return output;
}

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
float3 applyHeightFog(float3 lit, float3 worldPosition, float scatter) {
    float3 toPoint = worldPosition - camera.cameraWorldPosition;
    float h = camera.cameraWorldPosition.y - camera.fog.height;
    float tau = camera.fog.density * length(toPoint) * exp(-camera.fog.heightFalloff * h) *
                fogHeightIntegral(camera.fog.heightFalloff * toPoint.y);
    float f = min(1.0 - exp(-tau), camera.fog.maxOpacity);
    float3 fogColor = applyFogSunInscattering(
        camera.fog.color, worldPosition, camera.cameraWorldPosition,
        camera.directionalLightCount, camera.directionalLights[0].direction,
        camera.directionalLights[0].color, camera.fog.sunInscatter);
    return lit * (1.0 - f) + fogColor * (f * scatter);
}

#include "../common/diffuse_gi_output.slang"

[shader("fragment")]
ATLANTIS_GI_FRAGMENT fragmentMain(Varying input) ATLANTIS_GI_TARGET {
    float4 texColor = baseColorSampler.Sample(input.uv);
    float3 baseColor = texColor.rgb * pushConstants.baseColorFactor.rgb;
    float alphaOut = texColor.a * pushConstants.baseColorFactor.a;
    // Plan 0042 Milestone 2 (Spec 0042 R6): alpha test, before any lighting
    // work. The cutoff is 0 unless the material is Mask, and alpha >= 0,
    // so Opaque/Blend materials never discard.
    if (alphaOut < pushConstants.alphaCutoff) discard;

    float metallic = clamp(pushConstants.metallicFactor, 0.0, 1.0);
    float roughness = clamp(pushConstants.roughnessFactor, 0.0, 1.0);
    float3 F0 = lerp(float3(0.04, 0.04, 0.04), baseColor, metallic);

    // Plan 0029 Section P12 (ADR-0074 Section 5/6)'s own identical
    // fragment-stage TBN reconstruction -- N_geo/T/B are the GEOMETRIC
    // frame (this file's own top comment); N is the normal-mapped
    // shading normal.
    float3 N_geo = normalize(input.worldNormal);
    float3 T = normalize(input.worldTangent - N_geo * dot(N_geo, input.worldTangent));
    float3 B = cross(N_geo, T) * input.tangentHandedness;
    float3 texelN = normalMapSampler.Sample(input.uv).rgb * 2.0 - 1.0;
    float3 N = normalize(texelN.x * T + texelN.y * B + texelN.z * N_geo);

    // Fragment-stage tangent rotation, on the GEOMETRIC tangent frame
    // (this file's own top comment).
    float rotation = pushConstants.anisotropyRotation;
    float cosR = cos(rotation);
    float sinR = sin(rotation);
    float3 Tr = normalize(T * cosR + B * sinR);
    float3 Br = normalize(cross(N_geo, Tr));

    float3 V = normalize(camera.cameraWorldPosition - input.worldPosition);
    float NdotV = max(dot(N, V), kMinDot);

    float3 Fibl = F0 + (max(float3(1.0 - roughness), F0) - F0) * pow(1.0 - NdotV, 5.0);
    float3 kD = (float3(1.0, 1.0, 1.0) - Fibl) * (1.0 - metallic);
    float3 irradiance = max(evaluateIrradianceSH(N), float3(0.0, 0.0, 0.0));
    float3 diffuseIbl = kD * baseColor * irradiance / kPi;

    // Filament's own cited Kulla 2017 roughness split -- see
    // pbr_anisotropic_ibl.slang's own top comment for the full citation.
    float alpha = roughness * roughness;
    float anisotropy = clamp(pushConstants.anisotropyFactor, -1.0, 1.0);
    float at = max(alpha * (1.0 + anisotropy), kMinAlpha);
    float ab = max(alpha * (1.0 - anisotropy), kMinAlpha);

    // Bent-normal IBL adaptation -- bends the (possibly normal-mapped) N
    // toward the rotated tangent frame's own anisotropic-normal
    // direction, exactly like pbr_anisotropic_ibl.slang's own identical
    // technique.
    float3 anisotropicTangent = cross(Br, V);
    float3 anisotropicNormal = cross(anisotropicTangent, Br);
    float3 bentNormal = normalize(lerp(N, anisotropicNormal, anisotropy));

    float3 R = reflect(-V, bentNormal);
    float samplingPerceptualRoughness = sqrt(sqrt(at * ab));
    float clampedSamplingRoughness = clamp(samplingPerceptualRoughness, 0.0, 1.0);
    float lod = clampedSamplingRoughness * (1.7 - 0.7 * clampedSamplingRoughness) * (kSpecularMipCount - 1.0);
    float3 prefiltered = environmentSampler.SampleLevel(R, lod).rgb;
    float2 dfg = dfgLutSampler.Sample(float2(NdotV, samplingPerceptualRoughness)).rg;
    float3 specularIbl = prefiltered * (F0 * dfg.x + dfg.y);

    float3 accumulated = diffuseIbl + specularIbl;

    // Plan 0041 Milestone 2 (Spec 0041 R6, ADR-0089 Decision 3): self-lit
    // colour, added after every lighting term and before the output
    // transform. Plan 0043 (Spec 0043 R2-R3): height fog is the one term
    // after it, on RGB only, behind a dynamically uniform branch rather
    // than a zero multiply -- density 0 must skip the exp()s entirely
    // (0 * inf would be NaN), so fog off is the unfogged value bit for bit.
    // Plan 0046 Milestone 1 (ADR-0096): the factor scaled by the emissive
    // texture -- white x factor is the factor exactly.
    float3 color = accumulated + pushConstants.emissiveFactor * emissiveSampler.Sample(input.uv).rgb;
    if (kPremultiplyDiffuseAlpha) {
        color -= diffuseIbl * (1.0 - alphaOut);
    }
    if (camera.fog.density > 0.0) {
        color = applyHeightFog(color, input.worldPosition, kPremultiplyDiffuseAlpha ? alphaOut : 1.0);
    }
    return ATLANTIS_GI_CLEAR(float4(color, alphaOut));
}

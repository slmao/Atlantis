// Spec 0336 / ADR 0370: Forward PBR 8-layer Texture2DArray terrain splatting shader
// (IBL 9-sampler + DirectLit 7-sampler variants; owns shared VS for deferred/terrain_splat_array).

#include "../deferred_opaque_probe/camera.slang"
#include "../common/pbr_surface.slang"
#include "../common/terrain_splat_array.slang"

[[vk::push_constant]]
ConstantBuffer<TerrainSplatArrayPushConstants> pushConstants;

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float2 uv;
    [[vk::location(2)]] float3 normal;
    [[vk::location(3)]] float4 tangent;
};

struct Varying {
    float4 position : SV_Position;
    float3 worldPosition;
    float3 worldNormal;
    float2 uv;
    float3 worldTangent;
    float tangentHandedness;
};

[[vk::binding(1, 0)]] Sampler2D splatWeight0Sampler;

#ifdef ATLANTIS_TERRAIN_IBL
[[vk::binding(2, 0)]] SamplerCube environmentSampler;
[[vk::binding(3, 0)]] Sampler2D dfgLutSampler;
[[vk::binding(4, 0)]] Sampler2D shadowMapSampler;
[[vk::binding(5, 0)]] Sampler2D splatWeight1Sampler;
[[vk::binding(6, 0)]] Sampler2D macroTintSampler;
[[vk::binding(7, 0)]] Sampler2DArray layerAlbedoHeightArray;
[[vk::binding(8, 0)]] Sampler2DArray layerNormalArray;
[[vk::binding(9, 0)]] Sampler2DArray layerArmArray;
#else
[[vk::binding(2, 0)]] Sampler2D shadowMapSampler;
[[vk::binding(3, 0)]] Sampler2D splatWeight1Sampler;
[[vk::binding(4, 0)]] Sampler2D macroTintSampler;
[[vk::binding(5, 0)]] Sampler2DArray layerAlbedoHeightArray;
[[vk::binding(6, 0)]] Sampler2DArray layerNormalArray;
[[vk::binding(7, 0)]] Sampler2DArray layerArmArray;
#endif

static const float kPointLightDistanceEpsilon = 1e-4;
static const float kSpecularMipCount = 9.0;

float3 cofactorNormal(float4x4 objectToWorld, float3 n) {
    float3x3 columns = transpose((float3x3)objectToWorld);
    float3 c0 = columns[0];
    float3 c1 = columns[1];
    float3 c2 = columns[2];
    float3 c1xc2 = cross(c1, c2);
    float3 normal = c1xc2 * n.x + cross(c2, c0) * n.y + cross(c0, c1) * n.z;
    return dot(c0, c1xc2) < 0.0 ? -normal : normal;
}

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

#include "../common/directional_shadow.slang"

#ifdef ATLANTIS_TERRAIN_IBL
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
#endif

static const float kFogSeriesThreshold = 1e-3;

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
    return min(1.0 - exp(-tau), camera.fog.maxOpacity);
}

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

[shader("fragment")]
float4 fragmentMain(Varying input) : SV_Target {
    float3 dWorldDx = ddx(input.worldPosition);
    float3 dWorldDy = ddy(input.worldPosition);

    TerrainSplatArraySurface splat = evaluateTerrainSplatArraySurface(
        splatWeight0Sampler, splatWeight1Sampler, macroTintSampler, layerAlbedoHeightArray, layerNormalArray,
        layerArmArray, input.uv, input.worldPosition, input.worldNormal, input.worldTangent, input.tangentHandedness,
        pushConstants);

    PbrSurface surface;
    surface.baseColor = splat.baseColor;
    surface.coverageAlpha = 1.0;
    surface.metallic = splat.metallic;
    surface.roughness = splat.roughness;
    surface.normal = splat.normal;
    surface.materialVisibility = splat.ao;
    surface.emissive = float3(0.0);

    float3 N = surface.normal;
    float3 V = normalize(camera.cameraWorldPosition - input.worldPosition);
    float alpha = max(surface.roughness * surface.roughness, kMinAlpha);
    float3 F0 = lerp(float3(0.04, 0.04, 0.04), surface.baseColor, surface.metallic);
    float3 diffuseColor = surface.baseColor * (1.0 - surface.metallic);

#ifdef ATLANTIS_TERRAIN_IBL
    float NdotV = max(dot(N, V), kMinDot);
    float2 dfg = dfgLutSampler.SampleLevel(float2(NdotV, surface.roughness), 0.0).rg;
    float3 energyComp = evaluatePbrSpecularEnergyCompensation(F0, dfg);
#else
    float3 energyComp = float3(1.0, 1.0, 1.0);
#endif

    float3 accumulated = float3(0.0, 0.0, 0.0);
    for (uint i = 0; i < camera.directionalLightCount; ++i) {
        float3 L = -camera.directionalLights[i].direction;
        float NdotL = max(dot(N, L), 0.0);
        if (NdotL > 0.0) {
            float3 radiance = camera.directionalLights[i].color * camera.directionalLights[i].intensity;
            float3 brdf = evaluatePbrDirect(surface, V, L, NdotL, alpha, F0, diffuseColor, energyComp);
            float shadowFactor = computeShadowFactor(input.worldPosition, N, NdotL, dWorldDx, dWorldDy);
            accumulated += shadowFactor * brdf * radiance * NdotL;
        }
    }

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
            if (NdotL > 0.0 && atten > 0.0) {
                float3 radiance = camera.pointLights[j].color * camera.pointLights[j].intensity * atten;
                float3 brdf = evaluatePbrDirect(surface, V, L, NdotL, alpha, F0, diffuseColor, energyComp);
                accumulated += brdf * radiance * NdotL;
            }
        }
    }

#ifdef ATLANTIS_TERRAIN_IBL
    float3 specAlbedo = evaluatePbrSpecularAlbedo(F0, dfg, energyComp);
    float3 kD = evaluatePbrDiffuseIblWeight(specAlbedo, surface.metallic);
    float3 irradiance = max(evaluateIrradianceSH(N), float3(0.0, 0.0, 0.0));
    float3 diffuseIbl = kD * surface.baseColor * irradiance / kPi;
    float3 dominantDir = evaluatePbrSpecularDominantDirection(N, V, surface.roughness);
    float lod = evaluatePbrEnvironmentMipLevel(surface.roughness, kSpecularMipCount - 1.0);
    float3 specularIbl = environmentSampler.SampleLevel(dominantDir, lod).rgb * specAlbedo;
    accumulated += surface.materialVisibility * (diffuseIbl + specularIbl);
#endif

    float3 color = accumulated;
    if (camera.fog.density > 0.0) {
        float fog = heightFogAmount(input.worldPosition);
        float3 fogColor = applyFogSunInscattering(
            camera.fog.color, input.worldPosition, camera.cameraWorldPosition,
            camera.directionalLightCount, camera.directionalLights[0].direction,
            camera.directionalLights[0].color, camera.fog.sunInscatter);
        color = color * (1.0 - fog) + fogColor * fog;
    }
    return float4(color, 1.0);
}

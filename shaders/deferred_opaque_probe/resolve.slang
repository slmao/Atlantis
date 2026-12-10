#include "../common/pbr_surface.slang"
#include "records.slang"
#include "camera.slang"

struct ResolvePush {
    float4x4 inverseRelativeProjection;
    float2 inverseExtent;
    float2 padding;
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
#if PROBE_ENVIRONMENT
        float3 viewRay = normalize(float3(ndc.x / camera.projection[0][0], ndc.y / camera.projection[1][1], -1.0));
        float3 direction = normalize(mul(transpose((float3x3)camera.view), viewRay));
        return environmentSampler.SampleLevel(direction, 0.0);
#else
        return float4(0.05, 0.05, 0.08, 1.0);
#endif
    }

    if (payload.a == 3.0) return float4(payload.rgb, 1.0);

    float depth = depthImage.Load(address);
    float viewDistance = camera.projection[2][3] / (depth + camera.projection[2][2]);
    float3 relativePosition = mul(resolve.inverseRelativeProjection, float4(ndc, 0.0, 1.0)).xyz * viewDistance;
    float3 worldPosition = camera.cameraWorldPosition + relativePosition;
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
    float3 accumulated = float3(0.0);
    for (uint i = 0; i < camera.directionalLightCount; ++i) {
        float3 light = -camera.directionalLights[i].direction;
        float ndotl = max(dot(normal, light), 0.0);
        if (ndotl > 0.0) {
            float3 radiance = camera.directionalLights[i].color * camera.directionalLights[i].intensity;
            float3 brdf = evaluatePbrDirect(surface, view, light, ndotl, alpha, f0, diffuseColor);
            accumulated += computeShadowFactor(worldPosition) * brdf * radiance * ndotl;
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
                float3 brdf = evaluatePbrDirect(surface, view, light, ndotl, alpha, f0, diffuseColor);
                accumulated += brdf * radiance * ndotl;
            }
        }
    }

#if PROBE_ENVIRONMENT
    if (payload.a == 2.0
#if PROBE_SCREEN_AO
        || payload.a == 4.0
#endif
        ) {
        float ndotv = max(dot(normal, view), kMinDot);
        float3 fresnel = f0 + (max(float3(1.0 - surface.roughness), f0) - f0) * pow(1.0 - ndotv, 5.0);
        float3 kd = (float3(1.0) - fresnel) * (1.0 - surface.metallic);
        float3 irradiance = max(evaluateIrradianceSH(normal), float3(0.0));
        float3 diffuse = kd * surface.baseColor * irradiance / kPi;
        float lod = surface.roughness * 8.0;
        float3 prefiltered = environmentSampler.SampleLevel(reflect(-view, normal), lod).rgb;
        float2 dfg = dfgLutSampler.SampleLevel(float2(ndotv, surface.roughness), 0.0).rg;
        float3 indirect = surface.materialVisibility * (diffuse + prefiltered * (f0 * dfg.x + dfg.y));
#if PROBE_SCREEN_AO
        if (payload.a == 2.0) {
            // Full-resolution visibility shares the GBuffer's pixel grid. Use its
            // integer address so AO sampling does not change NDC rounding.
            float visibility = visibilitySampler.Load(address).r;
            float diffuseVisibility = min(surface.materialVisibility, lerp(1.0, visibility, ATLANTIS_SCREEN_AO_STRENGTH));
            if (diffuseVisibility < surface.materialVisibility)
                indirect += (diffuseVisibility - surface.materialVisibility) * diffuse;
        }
#endif
        accumulated += indirect;
    }
#endif
    float3 color = accumulated + surface.emissive;
    if (camera.fog.density > 0.0) {
        float fog = heightFogAmount(worldPosition);
        color = color * (1.0 - fog) + camera.fog.color * fog;
    }
    return float4(color, 1.0);
}

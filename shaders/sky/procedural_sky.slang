// Spec 0355 / ADR 0389: Forward / Android procedural physical sky + drifting cloud dome.
// Fragment-only variant sharing sky's vertex shader (kSkyClipDepth = 0.999999, SAMPLER_COUNT 0).

#include "../deferred_opaque_probe/camera.slang"
#include "../common/diffuse_gi_output.slang"

struct Varying {
    float4 position : SV_Position;
    float2 uv;
};

[shader("fragment")]
ATLANTIS_GI_FRAGMENT fragmentMain(Varying input) ATLANTIS_GI_TARGET {
    float2 ndc = input.uv * 2.0 - 1.0;
    float3 viewSpaceDir = normalize(float3(ndc.x / camera.projection[0][0], ndc.y / camera.projection[1][1], -1.0));
    float3 worldSpaceDir = normalize(mul(transpose((float3x3)camera.view), viewSpaceDir));

    bool hasSun = camera.directionalLightCount > 0u;
    float3 toSun = hasSun ? normalize(-camera.directionalLights[0].direction) : float3(0.0, 1.0, 0.0);
    float3 sunColor = hasSun ? camera.directionalLights[0].color : float3(1.0, 1.0, 1.0);
    float sunIntensity = hasSun ? camera.directionalLights[0].intensity : 0.0;
    float3 skyRgb = evaluateProceduralSky(worldSpaceDir, toSun, sunColor, sunIntensity, hasSun, camera.skyAtmosphere,
                                          0.0, camera.cameraWorldPosition.xz);
    return ATLANTIS_GI_CLEAR(float4(skyRgb, 1.0));
}

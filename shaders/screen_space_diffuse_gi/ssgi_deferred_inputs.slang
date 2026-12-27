#include "../common/pbr_surface.slang"
#include "../deferred_opaque_probe/camera.slang"
#include "../deferred_opaque_probe/records.slang"
#include "../deferred_opaque_probe/diffuse_lighting.slang"

[[vk::binding(1, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(2, 0)]] Sampler2D<float4> sceneColor;
[[vk::binding(3, 0)]] Sampler2D<float4> sceneShading;
[[vk::binding(4, 0)]] Sampler2D<float4> scenePayload;

bool receivesGi(float materialClass, float metallic, float depth) {
    float baseClass = baseDeferredMaterialClass(materialClass);
    bool standard = baseClass == 1.0 || baseClass == 2.0 || baseClass == 4.0;
    return standard && metallic <= 0.95 && isfinite(depth) && depth > 0.0 && depth <= 65000.0;
}

float worldTransmittance(int2 pixel, float depth) {
    if (camera.fog.density <= 0.0) return 1.0;
    float3 relative = mul(transpose((float3x3)camera.view), viewPosition(pixel, depth));
    return 1.0 - heightFogAmount(camera.cameraWorldPosition + relative);
}

float deferredReceiverDepth(int2 pixel) {
    float hardware = sceneDepth.Load(int3(pixel, 0));
    if (hardware >= 1.0) return 0.0;
    float depth = viewDepth(hardware);
    float materialClass = scenePayload.Load(int3(pixel, 0)).a;
    float metallic = sceneShading.Load(int3(pixel, 0)).w;
    return receivesGi(materialClass, metallic, depth) ? depth : 0.0;
}

bool deferredDonor(int2 pixel, float depth) {
    float4 shading = sceneShading.Load(int3(pixel, 0));
    return shading.w < 0.55 && shading.z >= 0.42 &&
           receivesGi(scenePayload.Load(int3(pixel, 0)).a, shading.w, depth) &&
           worldTransmittance(pixel, depth) >= 0.8;
}

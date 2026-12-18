#include "ssgi_common.slang"

#ifdef ATLANTIS_DEFERRED_SSGI
#include "ssgi_deferred_inputs.slang"
[[vk::binding(5, 0)]] Sampler2D<float4> sceneSurface;
[[vk::binding(6, 0)]] Sampler2D<float4> traceResult;
#if DEFERRED_SSGI_AO
[[vk::binding(7, 0)]] Sampler2D<float2> sceneVisibility;
#endif
[[vk::binding(7 + DEFERRED_SSGI_AO, 0)]] Sampler2D dfgLutSampler;

float3 deferredDiffuseDifference(int2 pixel, float3 here, float3 incoming) {
    const int3 address = int3(pixel, 0);
    float materialClass = scenePayload.Load(address).a;
    float4 surface = sceneSurface.Load(address);
    float4 shading = sceneShading.Load(address);
    float transmittance = worldTransmittance(pixel, -here.z);
    if (materialClass == 1.0)
        return incoming * (surface.rgb * (1.0 - shading.w) / kPi * transmittance);
    float3 normal = decodeOctahedralNormal(shading.xy);
    float3 view = mul(transpose((float3x3)camera.view), normalize(-here));
    float ndotv = max(dot(normal, view), kMinDot);
    float3 f0 = lerp(float3(0.04), surface.rgb, shading.w);
    float2 dfg = dfgLutSampler.SampleLevel(float2(ndotv, shading.z), 0.0).rg;
    float3 energyComp = evaluatePbrSpecularEnergyCompensation(f0, dfg);
    float3 specAlbedo = evaluatePbrSpecularAlbedo(f0, dfg, energyComp);
    DEFERRED_DIFFUSE_IBL_TERMS(specAlbedo, shading.w, surface.rgb, normal);
    float visibility = surface.a;
#if DEFERRED_SSGI_AO
    if (materialClass == 2.0) visibility = DEFERRED_DIFFUSE_VISIBILITY(visibility, sceneVisibility.Load(address).r);
#endif
    float3 response = visibility * kd * surface.rgb / kPi;
    float3 fallback = visibility * diffuse;
    return incoming * (response * transmittance) - fallback * transmittance;
}
#else
[[vk::binding(0, 0)]] Sampler2D<float4> mainColor;
[[vk::binding(1, 0)]] Sampler2D<float4> response;
[[vk::binding(2, 0)]] Sampler2D<float4> diffuseRecord;
[[vk::binding(3, 0)]] Sampler2D<float4> traceResult;
#endif

float recordedDepth(int2 pixel) {
    if (!inExtent(pixel, settings.extent)) return 0.0;
#ifdef ATLANTIS_DEFERRED_SSGI
    return deferredReceiverDepth(pixel);
#else
    return abs(diffuseRecord.Load(int3(pixel, 0)).a);
#endif
}

float3 deltaAt(int2 pixel, float3 center) {
    float depth = recordedDepth(pixel);
    return depth > 0.0 ? viewPosition(pixel, depth) - center : 0.0;
}

float3 normalAt(int2 pixel, float3 center) {
    return facingNormal(center,
        nearerSlope(deltaAt(pixel + int2(1, 0), center), -deltaAt(pixel - int2(1, 0), center)),
        nearerSlope(deltaAt(pixel + int2(0, 1), center), -deltaAt(pixel - int2(0, 1), center)));
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    const int2 pixel = int2(position.xy);
#ifdef ATLANTIS_DEFERRED_SSGI
    const float4 base = sceneColor.Load(int3(pixel, 0));
    float depth = deferredReceiverDepth(pixel);
    if (depth == 0.0) return base;
    float3 here = viewPosition(pixel, depth);
#else
    const float4 base = mainColor.Load(int3(pixel, 0));
    const float4 fallback = diffuseRecord.Load(int3(pixel, 0));
    if (fallback.a == 0.0) return base;
    float3 here = viewPosition(pixel, abs(fallback.a));
#endif
    float3 n = normalAt(pixel, here);
    if (dot(n, n) < 0.5) return base;
    uint2 halfExtent = (settings.extent + 1) / 2;
    int2 halfPixel = pixel / 2;
    const int2 offsets[9] = {int2(0, 0), int2(1, 0), int2(-1, 0), int2(0, 1), int2(0, -1),
                             int2(2, 0), int2(-2, 0), int2(0, 2), int2(0, -2)};
    float4 sum = 0.0;
    float total = 0.0;
    [unroll]
    for (int i = 0; i < 9; ++i) {
        int2 tap = halfPixel + offsets[i];
        if (!inExtent(tap, halfExtent)) continue;
        int2 samplePixel = min(tap * 2 + 1, int2(settings.extent) - 1);
        float depth = recordedDepth(samplePixel);
        if (depth == 0.0) continue;
        float3 samplePosition = viewPosition(samplePixel, depth);
        float planeOffset = abs(dot(samplePosition - here, n));
        float planeTolerance = max(0.012, 0.0045 * depth);
        if (planeOffset > planeTolerance || abs(depth + here.z) > max(0.075, 0.033 * depth)) continue;
        float distanceWeight = i == 0 ? 2.0 : i < 5 ? 1.0 : 0.5;
        float kernel = distanceWeight * saturate(1.0 - planeOffset / planeTolerance);
        float4 bounced = traceResult.Load(int3(tap, 0));
        if (bounced.a > 0.0 && dot(n, normalAt(samplePixel, samplePosition)) < 0.85) continue;
        sum += float4(bounced.rgb * bounced.a, bounced.a) * kernel;
        total += kernel;
    }
    if (sum.a <= 0.00001) return base;
    float3 incoming = sum.rgb / sum.a;
#ifdef ATLANTIS_DEFERRED_SSGI
    float3 correction = min(0.5, sum.a / total) * deferredDiffuseDifference(pixel, here, incoming);
#else
    float3 screenDiffuse = incoming * response.Load(int3(pixel, 0)).rgb;
    float3 correction = min(0.5, sum.a / total) * (screenDiffuse - fallback.rgb);
#endif
    // Protect directly lit controls and keep single-hit estimate outliers bounded.
    float maximumChange = 0.002 + min(0.065, max(luminance(base.rgb), 0.0) * 0.18);
    float peak = max(abs(correction.r), max(abs(correction.g), abs(correction.b)));
    correction *= min(1.0, maximumChange / max(peak, 0.00001));
    return float4(max(base.rgb + correction, 0.0), base.a);
}

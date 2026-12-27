#include "ssgi_common.slang"

#ifdef ATLANTIS_DEFERRED_SSGI
#include "ssgi_deferred_inputs.slang"
[[vk::binding(5, 0)]] Sampler2D<float4> sceneSurface;
[[vk::binding(6, 0)]] Sampler2D<float4> traceResult;
#if DEFERRED_SSGI_AO
[[vk::binding(7, 0)]] Sampler2D<float2> sceneVisibility;
#endif
[[vk::binding(7 + DEFERRED_SSGI_AO, 0)]] Sampler2D dfgLutSampler;
#else
[[vk::binding(0, 0)]] Sampler2D<float4> mainColor;
[[vk::binding(1, 0)]] Sampler2D<float4> response;
[[vk::binding(2, 0)]] Sampler2D<float4> diffuseRecord;
[[vk::binding(3, 0)]] Sampler2D<float4> traceResult;

float recordedDepth(int2 pixel) {
    if (!inExtent(pixel, settings.extent)) return 0.0;
    return abs(diffuseRecord.Load(int3(pixel, 0)).a);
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
#endif

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    const int2 pixel = int2(position.xy);
    const int3 address = int3(pixel, 0);
#ifdef ATLANTIS_DEFERRED_SSGI
    const float4 base = sceneColor.Load(address);
    float depth = deferredReceiverDepth(pixel);
    if (depth == 0.0) return base;
    float3 here = viewPosition(pixel, depth);
    float4 shading = sceneShading.Load(address);
    float3 worldN = decodeOctahedralNormal(shading.xy);
    float3 viewN = normalize(mul((float3x3)camera.view, worldN));
    if (!all(isfinite(viewN)) || dot(viewN, viewN) < 0.5) return base;
#else
    const float4 base = mainColor.Load(address);
    const float4 fallback = diffuseRecord.Load(address);
    float depth = abs(fallback.a);
    if (depth == 0.0) return base;
    float3 here = viewPosition(pixel, depth);
    float3 viewN = normalAt(pixel, here);
    if (dot(viewN, viewN) < 0.5) return base;
#endif

    uint2 halfExtent = (settings.extent + 1) / 2;
    int2 halfPixel = pixel / 2;

    // 5x5 half-resolution plane- and normal-aware bilateral filter.
    float4 sum = 0.0;
    float total = 0.0;
    [unroll]
    for (int dy = -2; dy <= 2; ++dy) {
        [unroll]
        for (int dx = -2; dx <= 2; ++dx) {
            int2 tap = halfPixel + int2(dx, dy);
            if (!inExtent(tap, halfExtent)) continue;
            int2 samplePixel = min(tap * 2 + 1, int2(settings.extent) - 1);
#ifdef ATLANTIS_DEFERRED_SSGI
            float sDepth = deferredReceiverDepth(samplePixel);
#else
            float sDepth = recordedDepth(samplePixel);
#endif
            if (sDepth == 0.0) continue;
            float3 samplePos = viewPosition(samplePixel, sDepth);
            float planeOffset = abs(dot(samplePos - here, viewN));
            float planeTol = max(0.025, 0.012 * depth);
            float zRel = abs(sDepth - depth) / max(depth, 0.1);
            if (planeOffset > planeTol || zRel > 0.10) continue;

#ifdef ATLANTIS_DEFERRED_SSGI
            float3 sWorldN = decodeOctahedralNormal(sceneShading.Load(int3(samplePixel, 0)).xy);
            float nDot = dot(worldN, sWorldN);
#else
            float3 sViewN = normalAt(samplePixel, samplePos);
            float nDot = dot(viewN, sViewN);
#endif
            if (nDot < 0.65) continue;

            float spatial = exp(-0.18 * float(dx * dx + dy * dy));
            float planeW = saturate(1.0 - planeOffset / planeTol);
            float normW = saturate((nDot - 0.65) / 0.35);
            float kernel = spatial * planeW * normW;
            sum += traceResult.Load(int3(tap, 0)) * kernel;
            total += kernel;
        }
    }
    if (total <= 1e-5) return base;

#ifdef ATLANTIS_DEFERRED_SSGI
    // Deferred trace stores total unbiased indirect radiance (E / pi) with sample count in alpha.
    float3 indirectIrradiance = (sum.rgb / total) * kPi;
    float materialClass = baseDeferredMaterialClass(scenePayload.Load(address).a);
    float4 surface = sceneSurface.Load(address);
    float transmittance = worldTransmittance(pixel, -here.z);
    if (materialClass == 1.0) {
        float3 directResp = surface.rgb * (1.0 - shading.w) / kPi * transmittance;
        return float4(max(base.rgb + indirectIrradiance * directResp, 0.0), base.a);
    }

    float3 view = mul(transpose((float3x3)camera.view), normalize(-here));
    float ndotv = max(dot(worldN, view), kMinDot);
    float3 f0 = lerp(float3(0.04), surface.rgb, shading.w);
    float2 dfg = dfgLutSampler.SampleLevel(float2(ndotv, shading.z), 0.0).rg;
    float3 energyComp = evaluatePbrSpecularEnergyCompensation(f0, dfg);
    float3 specAlbedo = evaluatePbrSpecularAlbedo(f0, dfg, energyComp);
    DEFERRED_DIFFUSE_IBL_TERMS(specAlbedo, shading.w, surface.rgb, worldN);

    float matVis = surface.a;
    float3 diffuseVisInBase = float3(matVis);
#if DEFERRED_SSGI_AO
    if (materialClass == 2.0) {
        diffuseVisInBase = DEFERRED_DIFFUSE_VISIBILITY(matVis, sceneVisibility.Load(address).r, surface.rgb);
    }
#endif
    float3 albedoBrdf = kd * surface.rgb / kPi;
    float3 diffuseInBase = diffuseVisInBase * diffuse;
    // HDRP-aligned AO coupling (Lit.hlsl:2064): apply multi-bounce AO consistently to total indirect diffuse.
    float3 diffuseNew = albedoBrdf * diffuseVisInBase * indirectIrradiance;
    return float4(max(base.rgb + (diffuseNew - diffuseInBase) * transmittance, 0.0), base.a);
#else
    float3 hitIrradiance = sum.rgb / total;
    float hitCoverage = saturate(sum.a / total);
    float3 delta = hitIrradiance * response.Load(address).rgb - hitCoverage * fallback.rgb;
    return float4(max(base.rgb + delta, 0.0), base.a);
#endif
}

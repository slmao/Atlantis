#if defined(ATLANTIS_DEFERRED_PASSTHROUGH)
#include "../deferred_opaque_probe/records.slang"
#define ATLANTIS_GI_FRAGMENT OpaqueRecords
#define ATLANTIS_GI_TARGET
OpaqueRecords forwardOpaqueRecord(float4 color) {
    return {float4(0.0), float4(0.0), float4(color.rgb, 3.0)};
}
#define ATLANTIS_GI_CLEAR(color) forwardOpaqueRecord(color)
#elif defined(ATLANTIS_SSGI)
struct DiffuseGiOutput {
    float4 color : SV_Target0;
    float4 response : SV_Target1;
    float4 fallback : SV_Target2;
};
#define ATLANTIS_GI_FRAGMENT DiffuseGiOutput
#define ATLANTIS_GI_TARGET

DiffuseGiOutput withoutDiffuseGi(float4 color) {
    return {color, float4(0.0), float4(0.0)};
}

DiffuseGiOutput diffuseGiOutput(float4 color, float3 response, float3 fallback,
                                float depth, float metal, float roughness, float transmittance) {
    if (metal > 0.95 || !isfinite(depth) || depth <= 0.0 || depth > 65000.0)
        return withoutDiffuseGi(color);
    bool donor = metal < 0.55 && roughness >= 0.42 && transmittance >= 0.8;
    return {color, float4(response * transmittance, 0.0),
            float4(fallback * transmittance, donor ? depth : -depth)};
}
#define ATLANTIS_GI_CLEAR(color) withoutDiffuseGi(color)
#else
#define ATLANTIS_GI_FRAGMENT float4
#define ATLANTIS_GI_TARGET : SV_Target
#define ATLANTIS_GI_CLEAR(color) (color)
#endif

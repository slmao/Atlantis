// Spec 0197 / ADR 0238 D1: unified output-transform shader replacing duplicated
// output_transform_unorm.slang / output_transform_srgb.slang and their 6
// shadow-grade / look-LUT wrapper combinations.
// - constant_id(0) kEncodeSrgb selects manual piecewise sRGB encode (for *_Unorm
//   targets) vs linear pass-through (for hardware-encoded *_Srgb targets).
// - constant_id(1) kApplyShadowGrade (under ATLANTIS_LOOK_LUT) toggles shadow
//   grading inside the unified 20-byte LUT output variant.

#ifndef ATLANTIS_OUTPUT_ENCODE_SRGB_DEFAULT
#define ATLANTIS_OUTPUT_ENCODE_SRGB_DEFAULT 0
#endif

[[vk::constant_id(0)]] const bool kEncodeSrgb = (ATLANTIS_OUTPUT_ENCODE_SRGB_DEFAULT != 0);

#if defined(ATLANTIS_LOOK_LUT)
[[vk::constant_id(1)]] const bool kApplyShadowGrade = false;
#endif

struct Varying {
    float4 position : SV_Position;
    float2 uv;
};

struct VertexInput {
    [[vk::location(0)]] float2 clipPosition;
};

[[vk::binding(0, 0)]]
Sampler2D hdrColorSampler;

#if defined(ATLANTIS_SHADOW_GRADE) || defined(ATLANTIS_LOOK_LUT)
#include "../common/shadow_grade.slang"
#endif

#if defined(ATLANTIS_LOOK_LUT)
#include "../common/look_lut.slang"
#endif

struct ExposurePushConstants {
    float exposureMultiplier;
#if defined(ATLANTIS_SHADOW_GRADE) || defined(ATLANTIS_LOOK_LUT)
    float strength;
    float lower;
    float upper;
#endif
#if defined(ATLANTIS_LOOK_LUT)
    float lookLutStrength;
#endif
};
[[vk::push_constant]]
ConstantBuffer<ExposurePushConstants> exposurePushConstants;

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    output.position = float4(input.clipPosition, 0.0, 1.0);
    output.uv = input.clipPosition * 0.5 + 0.5;
    return output;
}

[shader("fragment")]
float4 fragmentMain(Varying input) : SV_Target {
    float4 hdrColor = hdrColorSampler.Sample(input.uv);
    float3 linearColor = max(hdrColor.rgb, float3(0.0, 0.0, 0.0));
    float3 exposedColor = linearColor * exposurePushConstants.exposureMultiplier;
    float3 tonemapped = exposedColor / (float3(1.0, 1.0, 1.0) + exposedColor);
#if defined(ATLANTIS_LOOK_LUT)
    if (kApplyShadowGrade) {
        tonemapped = applyShadowGrade(tonemapped, exposurePushConstants.strength,
                                      exposurePushConstants.lower, exposurePushConstants.upper);
    }
    tonemapped = applyLookLut(tonemapped, exposurePushConstants.lookLutStrength);
#elif defined(ATLANTIS_SHADOW_GRADE)
    tonemapped = applyShadowGrade(tonemapped, exposurePushConstants.strength,
                                  exposurePushConstants.lower, exposurePushConstants.upper);
#endif

    float3 outputRgb = tonemapped;
    if (kEncodeSrgb) {
        outputRgb.r = tonemapped.r <= 0.0031308 ? tonemapped.r * 12.92 : 1.055 * pow(tonemapped.r, 1.0 / 2.4) - 0.055;
        outputRgb.g = tonemapped.g <= 0.0031308 ? tonemapped.g * 12.92 : 1.055 * pow(tonemapped.g, 1.0 / 2.4) - 0.055;
        outputRgb.b = tonemapped.b <= 0.0031308 ? tonemapped.b * 12.92 : 1.055 * pow(tonemapped.b, 1.0 / 2.4) - 0.055;
    }
    return float4(outputRgb, hdrColor.a);
}

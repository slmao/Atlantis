// Spec 0197 / ADR 0238 D1: unified output-transform shader replacing duplicated
// output_transform_unorm.slang / output_transform_srgb.slang and their 6
// shadow-grade / look-LUT wrapper combinations.
// - constant_id(0) kEncodeSrgb selects manual piecewise sRGB encode (for *_Unorm
//   targets) vs linear pass-through (for hardware-encoded *_Srgb targets).
// - constant_id(1) kApplyShadowGrade (under ATLANTIS_LOOK_LUT) toggles shadow
//   grading inside the unified 48-byte LUT output variant.
// - constant_id(2) kApplyLens toggles linear-HDR chromatic aberration and
//   procedural vignette before exposure, tone mapping, and look LUT (Spec 0220).

#ifndef ATLANTIS_OUTPUT_ENCODE_SRGB_DEFAULT
#define ATLANTIS_OUTPUT_ENCODE_SRGB_DEFAULT 0
#endif

[[vk::constant_id(0)]] const bool kEncodeSrgb = (ATLANTIS_OUTPUT_ENCODE_SRGB_DEFAULT != 0);

#if defined(ATLANTIS_LOOK_LUT) || defined(ATLANTIS_FILMIC_GRADE)
[[vk::constant_id(1)]] const bool kApplyShadowGrade = false;
#endif

[[vk::constant_id(2)]] const bool kApplyLens = false;

#if defined(ATLANTIS_FILMIC_GRADE)
[[vk::constant_id(3)]] const uint kToneMapOperator = 0u;
[[vk::constant_id(4)]] const bool kApplyLookLut = false;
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

#if defined(ATLANTIS_SHADOW_GRADE) || defined(ATLANTIS_LOOK_LUT) || defined(ATLANTIS_FILMIC_GRADE)
#include "../common/shadow_grade.slang"
#endif

#if defined(ATLANTIS_LOOK_LUT) || defined(ATLANTIS_FILMIC_GRADE)
#include "../common/look_lut.slang"
#endif

#if defined(ATLANTIS_FILMIC_GRADE)
#include "../common/filmic_tonemap.slang"
#endif

struct ExposurePushConstants {
    float exposureMultiplier;
#if defined(ATLANTIS_SHADOW_GRADE) || defined(ATLANTIS_LOOK_LUT) || defined(ATLANTIS_FILMIC_GRADE)
    float strength;
    float lower;
    float upper;
#endif
#if defined(ATLANTIS_LOOK_LUT) || defined(ATLANTIS_FILMIC_GRADE)
    float lookLutStrength;
#endif
    float vignetteK;
    float vignetteSmoothnessExp;
    float vignetteRoundnessExp;
    float vignetteRounded;
    float caAmount;
    float screenWidth;
    float screenHeight;
#if defined(ATLANTIS_FILMIC_GRADE)
    float contrast;
    float saturation;
    float temperature;
    float tint;
    float4 liftAndPad;
    float4 invGammaAndPad;
    float4 gainAndAgxPunchy;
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

float3 sampleChromaticAberration(float2 uv, float caAmount, float2 screenSize) {
    float2 coords = 2.0 * uv - 1.0;
    float2 diff = -coords * dot(coords, coords) * caAmount;
    int samples = clamp(int(length(screenSize * diff * 0.5)), 3, 6);
    float3 sum = float3(0.0, 0.0, 0.0);
    float3 filterSum = float3(0.0, 0.0, 0.0);
    for (int i = 0; i < samples; ++i) {
        float t = (float(i) + 0.5) / float(samples);
        float p = clamp(t * 3.0 - 0.5, 0.0, 2.0);
        float3 filter = float3(saturate(1.0 - p), saturate(1.0 - abs(p - 1.0)), saturate(p - 1.0));
        float2 pos = uv + diff * (float(i) / float(samples));
        float3 s = max(hdrColorSampler.SampleLevel(pos, 0.0).rgb, float3(0.0, 0.0, 0.0));
        sum += s * filter;
        filterSum += filter;
    }
    return sum / max(filterSum, float3(1e-8, 1e-8, 1e-8));
}

[shader("fragment")]
float4 fragmentMain(Varying input) : SV_Target {
    float4 hdrColor = hdrColorSampler.Sample(input.uv);
    float3 linearColor = max(hdrColor.rgb, float3(0.0, 0.0, 0.0));
    if (kApplyLens) {
        float2 screenSize = float2(exposurePushConstants.screenWidth, exposurePushConstants.screenHeight);
        if (exposurePushConstants.caAmount > 0.0) {
            linearColor = sampleChromaticAberration(input.uv, exposurePushConstants.caAmount, screenSize);
        }
        if (exposurePushConstants.vignetteK > 0.0) {
            float aspect = screenSize.x / max(screenSize.y, 1.0);
            float2 d = abs(input.uv - float2(0.5, 0.5)) * exposurePushConstants.vignetteK;
            d.x *= lerp(1.0, aspect, exposurePushConstants.vignetteRounded);
            d = pow(saturate(d), exposurePushConstants.vignetteRoundnessExp);
            float vfactor = pow(saturate(1.0 - dot(d, d)), exposurePushConstants.vignetteSmoothnessExp);
            linearColor *= vfactor;
        }
    }
    float3 exposedColor = linearColor * exposurePushConstants.exposureMultiplier;
#if defined(ATLANTIS_FILMIC_GRADE)
    exposedColor = applyWhiteBalance(exposedColor, exposurePushConstants.temperature, exposurePushConstants.tint);
    exposedColor = applyLinearContrast(exposedColor, exposurePushConstants.contrast);
    float3 tonemapped = applyToneMapOperator(exposedColor, kToneMapOperator, exposurePushConstants.gainAndAgxPunchy.w);
    tonemapped = applyPostTonemapGrade(tonemapped, exposurePushConstants.saturation,
                                       exposurePushConstants.liftAndPad.xyz,
                                       exposurePushConstants.invGammaAndPad.xyz,
                                       exposurePushConstants.gainAndAgxPunchy.xyz);
    if (kApplyShadowGrade) {
        tonemapped = applyShadowGrade(tonemapped, exposurePushConstants.strength,
                                      exposurePushConstants.lower, exposurePushConstants.upper);
    }
    if (kApplyLookLut) {
        tonemapped = applyLookLut(tonemapped, exposurePushConstants.lookLutStrength);
    }
#else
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
#endif

    float3 outputRgb = tonemapped;
    if (kEncodeSrgb) {
        outputRgb.r = tonemapped.r <= 0.0031308 ? tonemapped.r * 12.92 : 1.055 * pow(tonemapped.r, 1.0 / 2.4) - 0.055;
        outputRgb.g = tonemapped.g <= 0.0031308 ? tonemapped.g * 12.92 : 1.055 * pow(tonemapped.g, 1.0 / 2.4) - 0.055;
        outputRgb.b = tonemapped.b <= 0.0031308 ? tonemapped.b * 12.92 : 1.055 * pow(tonemapped.b, 1.0 / 2.4) - 0.055;
    }
    return float4(outputRgb, hdrColor.a);
}

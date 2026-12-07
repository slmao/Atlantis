// Plan 0024 Milestone 4 (ADR-0068 D-3/D-5/D-6/D-10); exposure widened
// from a fixed constant to a per-frame push constant by Plan 0031
// (ADR-0075/ADR-0068's own D-10 Amendment): the output-transform
// pass's own *_Unorm variant -- reads the scene-referred linear HDR
// intermediate (HdrColorTarget), applies the Reinhard tone-mapping
// curve (ADR-0068 D-5) at the per-frame exposure multiplier, then the
// exact piecewise sRGB transfer function (ADR-0068 D-6), and writes
// the encoded byte value directly. Never branched by MaterialKind --
// all three existing MaterialKinds' own accumulated linear radiance
// passes through this one shared pass identically. Drawn as one
// fullscreen triangle via the existing drawIndexed() path -- no
// non-indexed draw API. Shares its own descriptor contract (one
// Sampler binding, no uniform buffer -- plus a 4-byte push constant,
// Plan 0031) with output_transform_srgb.slang's own *_Srgb variant --
// see outputTransformExpectedDescriptorContract(). The two variants
// share identical tone-mapping math up to `tonemapped`; this one alone
// applies the manual OETF -- the *_Srgb variant relies on its own
// target's hardware encode instead, never both (ADR-0068 D-6's own
// double-encode-avoidance rule).

struct Varying {
    float4 position : SV_Position;
    float2 uv;
};

struct VertexInput {
    // A fixed, oversized NDC triangle -- (-1,-1), (3,-1), (-1,3) --
    // covering the full screen with exactly 3 vertices, baked into a
    // tiny, checked-in, persistent vertex buffer (never scene content,
    // never an Asset-System asset). No UV/normal/color attribute --
    // this pass's own UV is derived from clipPosition below.
    [[vk::location(0)]] float2 clipPosition;
};

// Binding 0, not 1 -- this pass's own sole binding (no uniform buffer
// at binding 0, unlike every MaterialKind's own contract), matching
// outputTransformExpectedDescriptorContract() exactly.
[[vk::binding(0, 0)]]
Sampler2D hdrColorSampler;

// Plan 0031 (ADR-0075 Decision 6/7; ADR-0068's own D-10 Amendment):
// the exposure multiplier, already computed once per frame in C++
// (exp2(exposureCompensationEv), Renderer::drawFrame()) -- this
// shader never computes exp2() itself, only the one multiply below.
#if defined(ATLANTIS_SHADOW_GRADE)
#include "../common/shadow_grade.slang"
#endif

#if defined(ATLANTIS_LOOK_LUT)
#include "../common/look_lut.slang"
#endif

struct ExposurePushConstants {
    float exposureMultiplier;
#if defined(ATLANTIS_SHADOW_GRADE)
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

    // ADR-0068 D-5: the max(...,0) floor is the *only* new clamp this
    // pass introduces, applied to raw linear radiance *before*
    // exposure/Reinhard -- a defensive guard against a theoretically-
    // impossible-but-unverified negative geometry-pass output. This
    // never reintroduces the removed pre-tonemap [0,1] clamp (ADR-0068
    // D-7) in a different guise -- any positive value, however large,
    // still reaches the curve unclipped.
    float3 linearColor = max(hdrColor.rgb, float3(0.0, 0.0, 0.0));
    float3 exposedColor = linearColor * exposurePushConstants.exposureMultiplier;
    float3 tonemapped = exposedColor / (float3(1.0, 1.0, 1.0) + exposedColor);
#if defined(ATLANTIS_SHADOW_GRADE)
    tonemapped = applyShadowGrade(tonemapped, exposurePushConstants.strength,
                                 exposurePushConstants.lower, exposurePushConstants.upper);
#endif
#if defined(ATLANTIS_LOOK_LUT)
    tonemapped = applyLookLut(tonemapped, exposurePushConstants.lookLutStrength);
#endif

    // ADR-0068 D-6: the exact piecewise sRGB transfer function -- never
    // a pow(x, 1/2.2) approximation.
    float3 encoded;
    encoded.r = tonemapped.r <= 0.0031308 ? tonemapped.r * 12.92 : 1.055 * pow(tonemapped.r, 1.0 / 2.4) - 0.055;
    encoded.g = tonemapped.g <= 0.0031308 ? tonemapped.g * 12.92 : 1.055 * pow(tonemapped.g, 1.0 / 2.4) - 0.055;
    encoded.b = tonemapped.b <= 0.0031308 ? tonemapped.b * 12.92 : 1.055 * pow(tonemapped.b, 1.0 / 2.4) - 0.055;

    // Alpha passes through unchanged (ADR-0068 D-5) -- this engine has
    // zero alpha-blending capability anywhere (blendEnable = VK_FALSE,
    // every Pipeline), so the final target's own alpha channel stays
    // inert, written for format-completeness only.
    return float4(encoded, hdrColor.a);
}

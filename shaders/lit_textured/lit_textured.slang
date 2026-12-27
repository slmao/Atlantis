// Plan 0019 Section P11 (Spec 0019 D6/D7/D8): a real combined image
// sampler binding, exactly like textured_quad.slang already has, plus
// the one-time frame lighting data (ADR-0062 D1/D5) read from the
// existing camera uniform binding's own newly-fragment-visible stage
// (ADR-0062 Decision 2). The CameraUniform layout below mirrors
// docs/plans/0019-lighting-foundation.md P7's own single authoritative field
// table field-for-field, offset-for-offset -- Milestone 6's own real
// Slang reflection is the actual verification of that claim, not this
// comment alone.

struct Varying {
    float4 position : SV_Position;
    float3 worldPosition;
    float3 worldNormal;
    float2 uv;
};

struct DirectionalLightGpu {
    float3 direction;
    float shadowPcf;
    float3 color;
    float intensity;
};

struct PointLightGpu {
    float3 position;
    float range;
    float3 color;
    float intensity;
};

struct CameraUniform {
    float4x4 view;
    float4x4 projection;
    uint directionalLightCount;
    uint pointLightCount;
    uint2 _pad1;
    DirectionalLightGpu directionalLights[1];
    // Plan 0040 (ADR-0088): 4 -> 64 point lights (kMaxPointLights).
    PointLightGpu pointLights[64];
};

[[vk::binding(0, 0)]]
ConstantBuffer<CameraUniform> camera;

struct PushConstants {
    float4x4 objectToWorld;
};

[[vk::push_constant]]
ConstantBuffer<PushConstants> pushConstants;

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float2 uv;
    [[vk::location(2)]] float3 normal;
};

[[vk::binding(1, 0)]]
Sampler2D texturedSampler;

// Spec 0019 D6: a documented, named constant -- never a bare literal.
#ifdef ATLANTIS_LOCAL_SHADOW
#define ATLANTIS_LOCAL_SHADOW_BINDING 2
#include "../common/local_shadow.slang"
#endif

static const float kPointLightDistanceEpsilon = 1e-4;

// BEGIN cofactorNormal -- ADR-0134 D1 (Spec 0067 R1). Byte-identical in all
// eleven lit vertex shaders, held to tests/renderer/cofactor_normal_reference.slang
// by tests/renderer/cofactor_normal_tests.cpp; change all twelve together.
// The normal's direction under any invertible world 3x3 M is
// sign(det M) * cof(M) * n, where cof(M) = [c1 x c2 | c2 x c0 | c0 x c1] =
// det(M) * transpose(inverse(M)) for M's columns c0, c1, c2. For a conformal
// M (rotation times uniform scale) it has the direction of M * n.
float3 cofactorNormal(float4x4 objectToWorld, float3 n) {
    float3x3 columns = transpose((float3x3)objectToWorld);
    float3 c0 = columns[0];
    float3 c1 = columns[1];
    float3 c2 = columns[2];
    float3 c1xc2 = cross(c1, c2);
    float3 normal = c1xc2 * n.x + cross(c2, c0) * n.y + cross(c0, c1) * n.z;
    return dot(c0, c1xc2) < 0.0 ? -normal : normal;
}
// END cofactorNormal

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    float4 worldPos4 = mul(pushConstants.objectToWorld, float4(input.position, 1.0));
    output.position = mul(camera.projection, mul(camera.view, worldPos4));
    output.worldPosition = worldPos4.xyz;
    // ADR-0134 D1 (Spec 0067; superseding Spec 0019 D7): the normal by
    // the object-to-world 3x3's cofactor, correct for any invertible
    // world matrix.
    output.worldNormal = cofactorNormal(pushConstants.objectToWorld, input.normal);
    output.uv = input.uv;
    return output;
}

#include "../common/diffuse_gi_output.slang"

[shader("fragment")]
ATLANTIS_GI_FRAGMENT fragmentMain(Varying input) ATLANTIS_GI_TARGET {
    float4 texColor = texturedSampler.Sample(input.uv);
    // Spec 0019 D6: N = normalize(worldNormal) -- interpolation across a
    // triangle does not preserve unit length.
    float3 N = normalize(input.worldNormal);
    float3 accumulated = float3(0.0, 0.0, 0.0);  // no ambient term -- explicit, see D6

    for (uint i = 0; i < camera.directionalLightCount; ++i) {
        float3 L = -camera.directionalLights[i].direction;
        float ndotl = max(dot(N, L), 0.0);
        accumulated += camera.directionalLights[i].color * camera.directionalLights[i].intensity * ndotl;
    }

    for (uint j = 0; j < camera.pointLightCount; ++j) {
        float3 toLight = camera.pointLights[j].position - input.worldPosition;
        float dist = max(length(toLight), kPointLightDistanceEpsilon);
        float3 L = toLight / dist;
        float ndotl = max(dot(N, L), 0.0);
        // Spec 0019 D6: explicitly non-physical, linear falloff -- zero
        // at range, one at dist == 0.
        float atten = clamp(1.0 - dist / camera.pointLights[j].range, 0.0, 1.0);
        #ifdef ATLANTIS_LOCAL_SHADOW
        if (ndotl > 0.0 && atten > 0.0)
            atten *= pointShadowVisibility(camera._pad1.x, j, -toLight, N, camera.pointLights[j].range, ndotl);
        #endif
        accumulated += camera.pointLights[j].color * camera.pointLights[j].intensity * ndotl * atten;
    }

    // Plan 0024 Milestone 4 (ADR-0068 D-7): the former "one and only
    // clamp, applied here" is removed -- this shader's own output is
    // now scene-referred linear HDR, written into a caller-owned
    // HdrColorTarget instead of the final presentable target. Tone-
    // mapping and the display transfer function now happen once,
    // downstream, in the new output-transform pass. No other line in
    // this function changes.
    return ATLANTIS_GI_CLEAR(float4(texColor.rgb * accumulated, texColor.a));
}

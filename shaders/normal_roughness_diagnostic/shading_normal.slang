struct CameraUniform {
    float4x4 view;
    float4x4 projection;
    float4 parameters;
};

struct PushConstants {
    float4x4 objectToWorld;
};

[[vk::binding(0, 0)]] ConstantBuffer<CameraUniform> camera;
[[vk::push_constant]] ConstantBuffer<PushConstants> pushConstants;

#ifdef ATLANTIS_DIAGNOSTIC_MAP
[[vk::binding(1, 0)]] Sampler2D materialMap;
#endif

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(2)]] float3 normal;
#ifdef ATLANTIS_DIAGNOSTIC_MAP
    [[vk::location(1)]] float2 uv;
    [[vk::location(3)]] float4 tangent;
#endif
};

struct Varying {
    float4 position : SV_Position;
    float3 worldNormal;
#ifdef ATLANTIS_DIAGNOSTIC_MAP
    float2 uv;
    float3 worldTangent;
    float tangentHandedness;
#endif
};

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
    output.worldNormal = cofactorNormal(pushConstants.objectToWorld, input.normal);
#ifdef ATLANTIS_DIAGNOSTIC_MAP
    output.uv = input.uv;
    output.worldTangent = mul((float3x3)pushConstants.objectToWorld, input.tangent.xyz);
    output.tangentHandedness = input.tangent.w;
#endif
    return output;
}

[shader("fragment")]
float4 fragmentMain(Varying input) : SV_Target {
#ifdef ATLANTIS_DIAGNOSTIC_MAP
    // This TBN reconstruction matches the opaque DirectLit and IBL shaders.
    float3 N_geo = normalize(input.worldNormal);
    float3 T = normalize(input.worldTangent - N_geo * dot(N_geo, input.worldTangent));
    float3 B = cross(N_geo, T) * input.tangentHandedness;
    float3 texelN = materialMap.Sample(input.uv).rgb * 2.0 - 1.0;
    float3 N = normalize(texelN.x * T + texelN.y * B + texelN.z * N_geo);
#else
    float3 N = normalize(input.worldNormal);
#endif
    return float4(saturate(0.5 * N + 0.5), 1.0);
}

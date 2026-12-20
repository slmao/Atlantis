// Spec 0247 / ADR 0288 D1, D3: canonical hardware-instanced static-mesh vertex
// shaders reading column-major objectToWorld from binding 1 (locations 4..7).
// Paired at pipeline creation with existing unmodified fragment shaders.

struct CameraUniform {
    float4x4 view;
    float4x4 projection;
};

[[vk::binding(0, 0)]]
ConstantBuffer<CameraUniform> camera;

float4x4 instanceMatrix(float4 col0, float4 col1, float4 col2, float4 col3) {
    return transpose(float4x4(col0, col1, col2, col3));
}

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

struct MinimalVertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float3 color;
    [[vk::location(4)]] float4 instanceCol0;
    [[vk::location(5)]] float4 instanceCol1;
    [[vk::location(6)]] float4 instanceCol2;
    [[vk::location(7)]] float4 instanceCol3;
};

struct MinimalVarying {
    float4 position : SV_Position;
    float3 color;
};

[shader("vertex")]
MinimalVarying minimalMeshVertexMain(MinimalVertexInput input) {
    MinimalVarying output;
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    output.position = mul(camera.projection, mul(camera.view, mul(objectToWorld, float4(input.position, 1.0))));
    output.color = input.color;
    return output;
}

struct UnlitVertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float2 uv;
    [[vk::location(4)]] float4 instanceCol0;
    [[vk::location(5)]] float4 instanceCol1;
    [[vk::location(6)]] float4 instanceCol2;
    [[vk::location(7)]] float4 instanceCol3;
};

struct UnlitVarying {
    float4 position : SV_Position;
    float2 uv;
};

[shader("vertex")]
UnlitVarying unlitTexturedVertexMain(UnlitVertexInput input) {
    UnlitVarying output;
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    output.position = mul(camera.projection, mul(camera.view, mul(objectToWorld, float4(input.position, 1.0))));
    output.uv = input.uv;
    return output;
}

struct LitPbrVertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float2 uv;
    [[vk::location(2)]] float3 normal;
    [[vk::location(4)]] float4 instanceCol0;
    [[vk::location(5)]] float4 instanceCol1;
    [[vk::location(6)]] float4 instanceCol2;
    [[vk::location(7)]] float4 instanceCol3;
};

struct LitPbrVarying {
    float4 position : SV_Position;
    float3 worldPosition;
    float3 worldNormal;
    float2 uv;
};

[shader("vertex")]
LitPbrVarying litPbrVertexMain(LitPbrVertexInput input) {
    LitPbrVarying output;
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    float4 worldPos4 = mul(objectToWorld, float4(input.position, 1.0));
    output.position = mul(camera.projection, mul(camera.view, worldPos4));
    output.worldPosition = worldPos4.xyz;
    output.worldNormal = cofactorNormal(objectToWorld, input.normal);
    output.uv = input.uv;
    return output;
}

struct LitPbrNormalMapVertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float2 uv;
    [[vk::location(2)]] float3 normal;
    [[vk::location(3)]] float4 tangent;
    [[vk::location(4)]] float4 instanceCol0;
    [[vk::location(5)]] float4 instanceCol1;
    [[vk::location(6)]] float4 instanceCol2;
    [[vk::location(7)]] float4 instanceCol3;
};

struct LitPbrNormalMapVarying {
    float4 position : SV_Position;
    float3 worldPosition;
    float3 worldNormal;
    float2 uv;
    float3 worldTangent;
    float tangentHandedness;
};

[shader("vertex")]
LitPbrNormalMapVarying litPbrNormalMapVertexMain(LitPbrNormalMapVertexInput input) {
    LitPbrNormalMapVarying output;
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    float4 worldPos4 = mul(objectToWorld, float4(input.position, 1.0));
    output.position = mul(camera.projection, mul(camera.view, worldPos4));
    output.worldPosition = worldPos4.xyz;
    output.worldNormal = cofactorNormal(objectToWorld, input.normal);
    output.uv = input.uv;
    output.worldTangent = mul((float3x3)objectToWorld, input.tangent.xyz);
    output.tangentHandedness = input.tangent.w;
    return output;
}

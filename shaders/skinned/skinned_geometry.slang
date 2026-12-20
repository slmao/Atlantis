// Spec 0249 / ADR 0290 D1-D3: canonical GPU-skinned instanced vertex shaders
// reading 60B static mesh attributes from binding 0 (locations 0..3),
// 80B per-instance objectToWorld + jointBase from binding 1 (locations 4..8),
// 24B per-vertex uint16x4 joints + float4 weights from binding 2 (locations 9..10),
// and 48B SkinMatrix3x4 rows from read-only set 0, binding 9.
// Paired at pipeline creation with existing unmodified fragment shaders.

struct CameraUniform {
    float4x4 view;
    float4x4 projection;
};

struct SkinMatrix3x4 {
    float4 row0;
    float4 row1;
    float4 row2;
};

[[vk::binding(0, 0)]]
ConstantBuffer<CameraUniform> camera;

[[vk::binding(9, 0)]]
StructuredBuffer<SkinMatrix3x4> skinJointMatrices;

float4x4 instanceMatrix(float4 col0, float4 col1, float4 col2, float4 col3) {
    return transpose(float4x4(col0, col1, col2, col3));
}

SkinMatrix3x4 blendSkinMatrix(uint jointBase, uint4 joints, float4 weights) {
    float wSum = weights.x + weights.y + weights.z + weights.w;
    float4 w = (wSum > 1e-8) ? (weights / wSum) : float4(1.0, 0.0, 0.0, 0.0);
    SkinMatrix3x4 m0 = skinJointMatrices[jointBase + joints.x];
    SkinMatrix3x4 m1 = skinJointMatrices[jointBase + joints.y];
    SkinMatrix3x4 m2 = skinJointMatrices[jointBase + joints.z];
    SkinMatrix3x4 m3 = skinJointMatrices[jointBase + joints.w];
    SkinMatrix3x4 outM;
    outM.row0 = m0.row0 * w.x + m1.row0 * w.y + m2.row0 * w.z + m3.row0 * w.w;
    outM.row1 = m0.row1 * w.x + m1.row1 * w.y + m2.row1 * w.z + m3.row1 * w.w;
    outM.row2 = m0.row2 * w.x + m1.row2 * w.y + m2.row2 * w.z + m3.row2 * w.w;
    return outM;
}

float3 applySkinPosition(SkinMatrix3x4 m, float3 pos) {
    float4 p = float4(pos, 1.0);
    return float3(dot(m.row0, p), dot(m.row1, p), dot(m.row2, p));
}

float3 applySkinDirection(SkinMatrix3x4 m, float3 dir) {
    float3 d = float3(dot(m.row0.xyz, dir), dot(m.row1.xyz, dir), dot(m.row2.xyz, dir));
    float len = length(d);
    return (len > 1e-8) ? (d / len) : dir;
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
    [[vk::location(8)]] uint instanceJointBase;
    [[vk::location(9)]] uint4 skinJoints;
    [[vk::location(10)]] float4 skinWeights;
};

struct MinimalVarying {
    float4 position : SV_Position;
    float3 color;
};

[shader("vertex")]
MinimalVarying minimalMeshVertexMain(MinimalVertexInput input) {
    MinimalVarying output;
    SkinMatrix3x4 skinM = blendSkinMatrix(input.instanceJointBase, input.skinJoints, input.skinWeights);
    float3 skinnedPos = applySkinPosition(skinM, input.position);
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    output.position = mul(camera.projection, mul(camera.view, mul(objectToWorld, float4(skinnedPos, 1.0))));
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
    [[vk::location(8)]] uint instanceJointBase;
    [[vk::location(9)]] uint4 skinJoints;
    [[vk::location(10)]] float4 skinWeights;
};

struct UnlitVarying {
    float4 position : SV_Position;
    float2 uv;
};

[shader("vertex")]
UnlitVarying unlitTexturedVertexMain(UnlitVertexInput input) {
    UnlitVarying output;
    SkinMatrix3x4 skinM = blendSkinMatrix(input.instanceJointBase, input.skinJoints, input.skinWeights);
    float3 skinnedPos = applySkinPosition(skinM, input.position);
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    output.position = mul(camera.projection, mul(camera.view, mul(objectToWorld, float4(skinnedPos, 1.0))));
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
    [[vk::location(8)]] uint instanceJointBase;
    [[vk::location(9)]] uint4 skinJoints;
    [[vk::location(10)]] float4 skinWeights;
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
    SkinMatrix3x4 skinM = blendSkinMatrix(input.instanceJointBase, input.skinJoints, input.skinWeights);
    float3 skinnedPos = applySkinPosition(skinM, input.position);
    float3 skinnedNormal = applySkinDirection(skinM, input.normal);
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    float4 worldPos4 = mul(objectToWorld, float4(skinnedPos, 1.0));
    output.position = mul(camera.projection, mul(camera.view, worldPos4));
    output.worldPosition = worldPos4.xyz;
    output.worldNormal = cofactorNormal(objectToWorld, skinnedNormal);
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
    [[vk::location(8)]] uint instanceJointBase;
    [[vk::location(9)]] uint4 skinJoints;
    [[vk::location(10)]] float4 skinWeights;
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
    SkinMatrix3x4 skinM = blendSkinMatrix(input.instanceJointBase, input.skinJoints, input.skinWeights);
    float3 skinnedPos = applySkinPosition(skinM, input.position);
    float3 skinnedNormal = applySkinDirection(skinM, input.normal);
    float3 skinnedTangent = applySkinDirection(skinM, input.tangent.xyz);
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    float4 worldPos4 = mul(objectToWorld, float4(skinnedPos, 1.0));
    output.position = mul(camera.projection, mul(camera.view, worldPos4));
    output.worldPosition = worldPos4.xyz;
    output.worldNormal = cofactorNormal(objectToWorld, skinnedNormal);
    output.uv = input.uv;
    output.worldTangent = mul((float3x3)objectToWorld, skinnedTangent);
    output.tangentHandedness = input.tangent.w;
    return output;
}

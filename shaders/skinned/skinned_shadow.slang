// Spec 0251 / ADR 0291 D1-D3: GPU-skinned instanced directional shadow caster
// vertex variants reading 80B objectToWorld + jointBase from binding 1 (locations 4..8),
// 24B per-vertex uint16x4 joints + float4 weights from binding 2 (locations 9..10),
// and 48B SkinMatrix3x4 rows from read-only set 0, binding 9.

struct SkinMatrix3x4 {
    float4 row0;
    float4 row1;
    float4 row2;
};

[[vk::binding(9, 0)]]
StructuredBuffer<SkinMatrix3x4> skinJointMatrices;

float4x4 instanceMatrix(float4 col0, float4 col1, float4 col2, float4 col3) {
    return transpose(float4x4(col0, col1, col2, col3));
}

float3 skinPosition(uint jointBase, uint4 joints, float4 weights, float3 pos) {
    float wSum = weights.x + weights.y + weights.z + weights.w;
    float4 w = (wSum > 1e-8) ? (weights / wSum) : float4(1.0, 0.0, 0.0, 0.0);
    SkinMatrix3x4 m0 = skinJointMatrices[jointBase + joints.x];
    SkinMatrix3x4 m1 = skinJointMatrices[jointBase + joints.y];
    SkinMatrix3x4 m2 = skinJointMatrices[jointBase + joints.z];
    SkinMatrix3x4 m3 = skinJointMatrices[jointBase + joints.w];
    float4 r0 = m0.row0 * w.x + m1.row0 * w.y + m2.row0 * w.z + m3.row0 * w.w;
    float4 r1 = m0.row1 * w.x + m1.row1 * w.y + m2.row1 * w.z + m3.row1 * w.w;
    float4 r2 = m0.row2 * w.x + m1.row2 * w.y + m2.row2 * w.z + m3.row2 * w.w;
    float4 p = float4(pos, 1.0);
    return float3(dot(r0, p), dot(r1, p), dot(r2, p));
}

#if defined(ATLANTIS_SKINNED_SHADOW_UBO)
struct LightSpaceUniform {
    float4x4 view;
    float4x4 projection;
};

[[vk::binding(0, 0)]]
ConstantBuffer<LightSpaceUniform> lightSpace;

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(4)]] float4 instanceCol0;
    [[vk::location(5)]] float4 instanceCol1;
    [[vk::location(6)]] float4 instanceCol2;
    [[vk::location(7)]] float4 instanceCol3;
    [[vk::location(8)]] uint instanceJointBase;
    [[vk::location(9)]] uint4 skinJoints;
    [[vk::location(10)]] float4 skinWeights;
};

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    float3 skinnedPos = skinPosition(input.instanceJointBase, input.skinJoints, input.skinWeights, input.position);
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    float4 worldPos = mul(objectToWorld, float4(skinnedPos, 1.0));
    return mul(lightSpace.projection, mul(lightSpace.view, worldPos));
}
#elif defined(ATLANTIS_SKINNED_SHADOW_CLIP)
struct PushConstants {
    float4x4 viewProjection;
};

[[vk::push_constant]]
ConstantBuffer<PushConstants> pushConstants;

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(4)]] float4 instanceCol0;
    [[vk::location(5)]] float4 instanceCol1;
    [[vk::location(6)]] float4 instanceCol2;
    [[vk::location(7)]] float4 instanceCol3;
    [[vk::location(8)]] uint instanceJointBase;
    [[vk::location(9)]] uint4 skinJoints;
    [[vk::location(10)]] float4 skinWeights;
};

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    float3 skinnedPos = skinPosition(input.instanceJointBase, input.skinJoints, input.skinWeights, input.position);
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    float4 worldPos = mul(objectToWorld, float4(skinnedPos, 1.0));
    return mul(pushConstants.viewProjection, worldPos);
}
#elif defined(ATLANTIS_SKINNED_SHADOW_MASK)
struct PushConstants {
    float4x4 viewProjection;
    float alphaCutoff;
    float baseColorAlpha;
    float2 _pad;
};

[[vk::push_constant]]
ConstantBuffer<PushConstants> pushConstants;

struct VertexInput {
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

struct Varying {
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    float3 skinnedPos = skinPosition(input.instanceJointBase, input.skinJoints, input.skinWeights, input.position);
    float4x4 objectToWorld = instanceMatrix(input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3);
    float4 worldPos = mul(objectToWorld, float4(skinnedPos, 1.0));
    output.position = mul(pushConstants.viewProjection, worldPos);
    output.uv = input.uv;
    return output;
}
#else
#error "Define one of ATLANTIS_SKINNED_SHADOW_UBO, ATLANTIS_SKINNED_SHADOW_CLIP, or ATLANTIS_SKINNED_SHADOW_MASK"
#endif

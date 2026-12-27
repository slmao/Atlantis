// Spec 0332 / ADR 0366: Selective post-depth RG16F screen-space motion vectors
// for moving opaque/Mask rigid bodies and GPU-skinned meshes.
// Static pixels retain the clear sentinel (-4.0, -4.0); dynamic pixels emit unjittered currUv - prevUv.

struct MotionCameraUniform {
    float4x4 currView;
    float4x4 currProjection;
    float4x4 currUnjitteredViewProj;
    float4x4 prevUnjitteredViewProj;
};

[[vk::binding(0, 0)]]
ConstantBuffer<MotionCameraUniform> motionCam;

#if defined(ATLANTIS_MOTION_MASK)
[[vk::binding(1, 0)]]
Sampler2D baseColorSampler;
#endif

#if defined(ATLANTIS_MOTION_SKINNED)
struct SkinMatrix3x4 {
    float4 row0;
    float4 row1;
    float4 row2;
};

[[vk::binding(9, 0)]]
StructuredBuffer<SkinMatrix3x4> skinJointMatrices;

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
#endif

struct MotionPushConstants {
    float4 currObjRow0;
    float4 currObjRow1;
    float4 currObjRow2;
    float4 prevObjRow0;
    float4 prevObjRow1;
    float4 prevObjRow2;
    uint currJointBase;
    uint prevJointBase;
    float alphaCutoff;
    float baseColorAlpha;
    uint4 flagsAndPad;
};

[[vk::push_constant]]
ConstantBuffer<MotionPushConstants> push;

static const uint kMotionFlagTeleportReset = 1u;

struct MotionVertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float2 uv;
#if defined(ATLANTIS_MOTION_SKINNED)
    [[vk::location(9)]] uint4 skinJoints;
    [[vk::location(10)]] float4 skinWeights;
#endif
};

struct MotionVarying {
    float4 position : SV_Position;
    [[vk::location(0)]] float4 currClip;
    [[vk::location(1)]] float4 prevClip;
    [[vk::location(2)]] float2 uv;
};

float4 transformAffine(float4 r0, float4 r1, float4 r2, float3 p) {
    float4 p4 = float4(p, 1.0);
    return float4(dot(r0, p4), dot(r1, p4), dot(r2, p4), 1.0);
}

[shader("vertex")]
MotionVarying vertexMain(MotionVertexInput input) {
    float3 currLocal = input.position;
    float3 prevLocal = input.position;
#if defined(ATLANTIS_MOTION_SKINNED)
    SkinMatrix3x4 currSkin = blendSkinMatrix(push.currJointBase, input.skinJoints, input.skinWeights);
    SkinMatrix3x4 prevSkin = blendSkinMatrix(push.prevJointBase, input.skinJoints, input.skinWeights);
    currLocal = applySkinPosition(currSkin, input.position);
    prevLocal = applySkinPosition(prevSkin, input.position);
#endif
    float4 currWorld = transformAffine(push.currObjRow0, push.currObjRow1, push.currObjRow2, currLocal);
    float4 prevWorld = transformAffine(push.prevObjRow0, push.prevObjRow1, push.prevObjRow2, prevLocal);

    // Match OpaqueRecords raster projection with a tiny depth pull to avoid 1-ULP LessOrEqual pinholes.
    float4 rasterClip = mul(motionCam.currProjection, mul(motionCam.currView, currWorld));
    rasterClip.z = max(rasterClip.z - 2e-5 * rasterClip.w, 0.0);

    MotionVarying output;
    output.position = rasterClip;
    output.currClip = mul(motionCam.currUnjitteredViewProj, currWorld);
    output.prevClip = mul(motionCam.prevUnjitteredViewProj, prevWorld);
    output.uv = input.uv;
    return output;
}

[shader("fragment")]
float2 fragmentMain(MotionVarying input) : SV_Target0 {
#if defined(ATLANTIS_MOTION_MASK)
    if (baseColorSampler.Sample(input.uv).a * push.baseColorAlpha < push.alphaCutoff) discard;
#endif
    if ((push.flagsAndPad.x & kMotionFlagTeleportReset) != 0u) return float2(2.0, 2.0);
    if (!all(isfinite(input.currClip)) || !all(isfinite(input.prevClip)) ||
        input.currClip.w <= 1e-5 || input.prevClip.w <= 1e-5) {
        return float2(2.0, 2.0);
    }
    float2 currUv = (input.currClip.xy / input.currClip.w) * 0.5 + 0.5;
    float2 prevUv = (input.prevClip.xy / input.prevClip.w) * 0.5 + 0.5;
    float2 mv = currUv - prevUv;
    if (!all(isfinite(mv))) return float2(2.0, 2.0);
    return clamp(mv, float2(-2.0, -2.0), float2(2.0, 2.0));
}

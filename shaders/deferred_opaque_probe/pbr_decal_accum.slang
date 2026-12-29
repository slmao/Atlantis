// Spec 0346 / ADR 0380: 3-MRT Deferred PBR decal DBuffer accumulation pass (uniform PremultipliedAlpha).
// Projects Albedo, tangent-space perturbed World Normal, and Roughness/Metallic/AO before DeferredResolve.

#include "camera.slang"
#include "records.slang"
#include "../common/decal_shapes.slang"

struct PbrDecalGpuRecord {
    float4 decalCol0;
    float4 decalCol1;
    float4 decalCol2;
    float4 decalCol3;
    float4 invCol0;
    float4 invCol1;
    float4 invCol2;
    float4 invCol3;
    // Linear albedo RGB + master opacity [0, 1].
    float4 baseColor;
    // x: shapeKind (0..4), y: param0, z: param1, w: param2
    float4 shapeParams;
    // x: normalFadeMin (<= -0.5 disables), y: verticalFade [0, 0.49], z: uvScaleX, w: uvScaleY
    float4 fadeAndUv;
    // x: roughness [0.04, 1], y: metallic [0, 1], z: aoStrength [0, 1], w: normalStrength [0, 2]
    float4 pbrFactors;
    float albedoWeight;
    float normalWeight;
    float pbrWeight;
    uint receiverMask; // bit 0 = Terrain, bit 1 = Geometry, bit 2 = Foliage
};

struct PbrDecalPush {
    float4x4 inverseRelativeProjection;
    float2 inverseExtent;
    uint firstInstance;
    uint flags;
};

[[vk::push_constant]]
ConstantBuffer<PbrDecalPush> push;

[[vk::binding(1, 0)]] Sampler2D<float> depthImage;
[[vk::binding(2, 0)]] Sampler2D<float4> shadingImage;
[[vk::binding(3, 0)]] Sampler2D<float4> payloadImage;
[[vk::binding(4, 0)]] Sampler2D<float4> albedoMap;
[[vk::binding(5, 0)]] Sampler2D<float4> normalMap;
[[vk::binding(6, 0)]] Sampler2D<float4> armMap;

[[vk::binding(9, 0)]] StructuredBuffer<PbrDecalGpuRecord> decalRecordsVert;
[[vk::binding(10, 0)]] StructuredBuffer<PbrDecalGpuRecord> decalRecordsFrag;

float4x4 matrixFromColumns(float4 c0, float4 c1, float4 c2, float4 c3) {
    return transpose(float4x4(c0, c1, c2, c3));
}

struct VertexInput {
    [[vk::location(0)]] float3 position;
    uint instanceIndex : SV_VulkanInstanceID;
};

struct Varying {
    float4 position : SV_Position;
    nointerpolation uint recordIndex : TEXCOORD0;
};

struct DBufferOutput {
    float4 albedo : SV_Target0; // (albedo.rgb * aC, aC)
    float4 normal : SV_Target1; // (worldNormal.xyz * aN, aN)
    float4 rma    : SV_Target2; // (roughness * aP, metallic * aP, ao * aP, aP)
};

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    uint idx = push.firstInstance + input.instanceIndex;
    PbrDecalGpuRecord rec = decalRecordsVert[idx];
    float4x4 decalToWorld = matrixFromColumns(rec.decalCol0, rec.decalCol1, rec.decalCol2, rec.decalCol3);
    float4 worldPos = mul(decalToWorld, float4(input.position, 1.0));
    output.position = mul(camera.projection, mul(camera.view, worldPos));
    output.recordIndex = idx;
    return output;
}

[shader("fragment")]
DBufferOutput fragmentMain(Varying input, float4 fragCoord : SV_Position) {
    int3 pixelAddr = int3(int2(fragCoord.xy), 0);
    float depth = depthImage.Load(pixelAddr);
    bool isSky = (depth >= 0.999999);
    float safeDepth = isSky ? 0.999999 : depth;

    float2 ndc = fragCoord.xy * push.inverseExtent * 2.0 - 1.0;
    float viewDistance = camera.projection[2][3] / (safeDepth + camera.projection[2][2]);
    float3 relativePosition = mul(push.inverseRelativeProjection, float4(ndc, 0.0, 1.0)).xyz * viewDistance;
    float3 worldPosition = camera.cameraWorldPosition + relativePosition;

    PbrDecalGpuRecord rec = decalRecordsFrag[input.recordIndex];
    float4x4 worldToDecal = matrixFromColumns(rec.invCol0, rec.invCol1, rec.invCol2, rec.invCol3);
    float3 localPos = mul(worldToDecal, float4(worldPosition, 1.0)).xyz;

    // Evaluate derivatives BEFORE any non-uniform discard so fwidth() stays valid across 2x2 quads.
    float shapeMask = evaluateAnalyticalDecalShape(localPos.xz, rec.shapeParams);
    float2 uv = (localPos.xz + 0.5) * rec.fadeAndUv.zw;
    float2 duvDx = ddx(uv);
    float2 duvDy = ddy(uv);

    if (isSky || abs(localPos.x) > 0.5 || abs(localPos.y) > 0.5 || abs(localPos.z) > 0.5) {
        discard;
    }

    float4 payload = payloadImage.Load(pixelAddr);
    float baseClass = baseDeferredMaterialClass(payload.a);
    if (payload.a == 0.0 || baseClass == 3.0) {
        discard;
    }
    uint pixelReceiverBit = isDeferredFoliageClass(payload.a)
                                ? 4u
                                : (isDeferredTerrainClass(payload.a) ? 1u : 2u);
    if ((rec.receiverMask & pixelReceiverBit) == 0u) {
        discard;
    }

    float vFade = 1.0;
    float vSpan = clamp(rec.fadeAndUv.y, 0.0, 0.49);
    if (vSpan > 1e-4) {
        vFade = smoothstep(0.0, vSpan, 0.5 - abs(localPos.y));
    }

    float3 baseNormal = decodeOctahedralNormal(shadingImage.Load(pixelAddr).xy);
    float nFade = 1.0;
    float nMin = rec.fadeAndUv.x;
    if (nMin > -0.5) {
        float3 decalUp = normalize(rec.decalCol1.xyz);
        float alignment = dot(baseNormal, decalUp);
        nFade = smoothstep(nMin, min(nMin + 0.15, 1.0), alignment);
    }

    float4 albedoSample = albedoMap.SampleGrad(uv, duvDx, duvDy);
    float masterAlpha = saturate(rec.baseColor.a * albedoSample.a * shapeMask * vFade * nFade);
    if (masterAlpha <= 1e-4) {
        discard;
    }

    float4 normalSample = normalMap.SampleGrad(uv, duvDx, duvDy);
    float4 armSample = armMap.SampleGrad(uv, duvDx, duvDy);

    // Build orthonormal OBB tangent basis around the underlying G-Buffer surface normal.
    float3 rawT = normalize(rec.decalCol0.xyz);
    if (abs(dot(rawT, baseNormal)) > 0.99) {
        rawT = normalize(rec.decalCol2.xyz);
    }
    float3 T = normalize(rawT - baseNormal * dot(rawT, baseNormal));
    float3 B = normalize(cross(baseNormal, T));
    if (dot(B, rec.decalCol2.xyz) < 0.0) {
        B = -B;
    }
    float3 tn = normalSample.xyz * 2.0 - 1.0;
    tn.xy *= clamp(rec.pbrFactors.w, 0.0, 2.0);
    float3 perturbedNormal = normalize(T * tn.x + B * tn.y + baseNormal * max(tn.z, 1e-3));

    float aoMul = lerp(1.0, saturate(armSample.r), saturate(rec.pbrFactors.z));
    float3 decalAlbedo = max(rec.baseColor.rgb * albedoSample.rgb * aoMul, float3(0.0));
    float roughness = clamp(rec.pbrFactors.x * armSample.g, 0.04, 1.0);
    float metallic = saturate(rec.pbrFactors.y * armSample.b);

    float aC = masterAlpha * saturate(rec.albedoWeight);
    float aN = masterAlpha * saturate(rec.normalWeight);
    float aP = masterAlpha * saturate(rec.pbrWeight);

    DBufferOutput outDb;
    outDb.albedo = float4(decalAlbedo * aC, aC);
    outDb.normal = float4(perturbedNormal * aN, aN);
    outDb.rma = float4(roughness * aP, metallic * aP, armSample.r * aP, aP);
    return outDb;
}

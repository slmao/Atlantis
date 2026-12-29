// Spec 0274 / ADR 0311 D1: hardware-instanced depth-projected ground decals.
// Rasterizes back faces (CullMode::Front) of a unit cube [-0.5, +0.5]^3 without
// a depth attachment, sampling scene opaque depth (binding 1) and optional sRGB
// decal texture (binding 2), and reading 176 B DecalGpuRecord entries from the
// shared storage buffer bound at set 0 binding 9 (vertex) and binding 10 (fragment).

#include "../deferred_opaque_probe/camera.slang"
#include "../common/decal_shapes.slang"

struct DecalGpuRecord {
    // Column-major 4x4 OBB transform (unit cube [-0.5, 0.5]^3 -> world).
    float4 decalCol0;
    float4 decalCol1;
    float4 decalCol2;
    float4 decalCol3;
    // Column-major 4x4 inverse OBB transform (world -> OBB local [-0.5, 0.5]^3).
    float4 invCol0;
    float4 invCol1;
    float4 invCol2;
    float4 invCol3;
    // Linear HDR RGB + straight alpha [0, 1].
    float4 color;
    // x: shapeKind (0=Quad, 1=Ring, 2=DashedRing, 3=SoftDisc, 4=DashedStrip)
    // y: param0 (Ring/DashedRing innerRadius [0..0.5], SoftDisc falloff, DashedStrip repeat)
    // z: param1 (DashedRing dashCount, DashedStrip duty [0..1])
    // w: param2 (phase / angular offset in cycles [0..1])
    float4 shapeParams;
    // x: normalFadeMin (cos max slope angle; <= -0.5 disables normal rejection)
    // y: verticalFade (fade fraction near |localPos.y| == 0.5, in [0, 0.5])
    // z: uvScaleX, w: uvScaleY
    float4 fadeAndUv;
};

struct ProjectedDecalPush {
    float4x4 inverseRelativeProjection;
    float2 inverseExtent;
    uint firstInstance;
    uint flags;
};

[[vk::push_constant]]
ConstantBuffer<ProjectedDecalPush> push;

[[vk::binding(1, 0)]]
Sampler2D<float> depthImage;

[[vk::binding(2, 0)]]
Sampler2D<float4> decalTexture;

[[vk::binding(9, 0)]]
StructuredBuffer<DecalGpuRecord> decalRecordsVert;

[[vk::binding(10, 0)]]
StructuredBuffer<DecalGpuRecord> decalRecordsFrag;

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

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    uint idx = push.firstInstance + input.instanceIndex;
    DecalGpuRecord rec = decalRecordsVert[idx];
    float4x4 decalToWorld = matrixFromColumns(rec.decalCol0, rec.decalCol1, rec.decalCol2, rec.decalCol3);
    float4 worldPos = mul(decalToWorld, float4(input.position, 1.0));
    output.position = mul(camera.projection, mul(camera.view, worldPos));
    output.recordIndex = idx;
    return output;
}

[shader("fragment")]
float4 fragmentMain(Varying input, float4 fragCoord : SV_Position) : SV_Target {
    int3 pixelAddr = int3(int2(fragCoord.xy), 0);
    float depth = depthImage.Load(pixelAddr);
    bool isSky = (depth >= 1.0);
    float safeDepth = isSky ? 0.999999 : depth;

    float2 ndc = fragCoord.xy * push.inverseExtent * 2.0 - 1.0;
    float viewDistance = camera.projection[2][3] / (safeDepth + camera.projection[2][2]);
    float3 relativePosition = mul(push.inverseRelativeProjection, float4(ndc, 0.0, 1.0)).xyz * viewDistance;
    float3 worldPosition = camera.cameraWorldPosition + relativePosition;

    DecalGpuRecord rec = decalRecordsFrag[input.recordIndex];
    float4x4 worldToDecal = matrixFromColumns(rec.invCol0, rec.invCol1, rec.invCol2, rec.invCol3);
    float3 localPos = mul(worldToDecal, float4(worldPosition, 1.0)).xyz;

    // Evaluate derivatives BEFORE any non-uniform discard so ddx/ddy/fwidth remain well-defined inside 2x2 quads.
    float3 dPdx = ddx(worldPosition);
    float3 dPdy = ddy(worldPosition);
    float shapeMask = evaluateAnalyticalDecalShape(localPos.xz, rec.shapeParams);
    float2 uv = (localPos.xz + 0.5) * rec.fadeAndUv.zw;
    float4 texSample = decalTexture.SampleLevel(uv, 0.0);

    if (isSky || abs(localPos.x) > 0.5 || abs(localPos.y) > 0.5 || abs(localPos.z) > 0.5) {
        discard;
    }

    // Vertical fade near top/bottom faces of OBB.
    float vFade = 1.0;
    float vSpan = clamp(rec.fadeAndUv.y, 0.0, 0.49);
    if (vSpan > 1e-4) {
        float distFromYEdge = 0.5 - abs(localPos.y);
        vFade = smoothstep(0.0, vSpan, distFromYEdge);
    }

    // Slope-normal fade rejecting steep surfaces relative to decal local +Y axis.
    float nFade = 1.0;
    float nMin = rec.fadeAndUv.x;
    if (nMin > -0.5) {
        float3 crossN = cross(dPdx, dPdy);
        float lenSq = dot(crossN, crossN);
        if (lenSq > 1e-12) {
            float3 geoNormal = crossN * rsqrt(lenSq);
            if (dot(geoNormal, -relativePosition) < 0.0) {
                geoNormal = -geoNormal;
            }
            float3 decalUp = normalize(rec.decalCol1.xyz);
            float alignment = abs(dot(geoNormal, decalUp));
            nFade = smoothstep(nMin, min(nMin + 0.15, 1.0), alignment);
        }
    }

    float finalAlpha = rec.color.a * texSample.a * shapeMask * vFade * nFade;
    if (finalAlpha <= 1e-4) {
        discard;
    }
    return float4(rec.color.rgb * texSample.rgb, saturate(finalAlpha));
}

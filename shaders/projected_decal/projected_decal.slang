// Spec 0271 / ADR 0308 D1: hardware-instanced depth-projected ground decals.
// Rasterizes back faces (CullMode::Front) of a unit cube [-0.5, +0.5]^3 without
// a depth attachment, sampling scene opaque depth (binding 1) and optional sRGB
// decal texture (binding 2), and reading 176 B DecalGpuRecord entries from the
// shared storage buffer bound at set 0 binding 9 (vertex) and binding 10 (fragment).

#include "../deferred_opaque_probe/camera.slang"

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

static const float kTwoPi = 6.28318530718;

float evaluateAnalyticalShape(float2 localXZ, float4 sp) {
    uint kind = (uint)(sp.x + 0.5);
    if (kind == 0u) {
        // Quad / TexturedQuad: soft 1-pixel edge anti-aliasing at box XZ boundary.
        float2 edgeDist = 0.5 - abs(localXZ);
        float d = min(edgeDist.x, edgeDist.y);
        float aa = max(fwidth(d), 1e-4);
        return saturate(d / aa);
    }

    if (kind == 1u || kind == 2u) {
        // Ring (1) or DashedRing (2): outer radius 0.5, inner radius sp.y in [0, 0.495].
        float r = length(localXZ);
        float aa = max(fwidth(r), 1e-4);
        float innerR = clamp(sp.y, 0.0, 0.495);
        float outerMask = 1.0 - smoothstep(0.5 - aa, 0.5, r);
        float innerMask = (innerR > 1e-4) ? smoothstep(innerR - aa, innerR, r) : 1.0;
        float coverage = outerMask * innerMask;
        if (kind == 2u) {
            float dashCount = max(sp.z, 1.0);
            float phase = sp.w;
            float angle = atan2(localXZ.y, localXZ.x); // [-pi, pi]
            float u = frac(angle / kTwoPi * dashCount + phase);
            float du = max(fwidth(angle / kTwoPi * dashCount), 1e-4);
            // 58% solid dash, 42% gap with anti-aliased transitions at 0 and 0.58.
            float duty = 0.58;
            float rise = smoothstep(0.0, min(du, 0.12), u);
            float fall = 1.0 - smoothstep(duty - min(du, 0.12), duty, u);
            coverage *= rise * fall;
        }
        return saturate(coverage);
    }

    if (kind == 3u) {
        // SoftDisc: smooth radial falloff from center (0) to radius 0.5.
        float r = saturate(length(localXZ) * 2.0);
        float falloff = max(sp.y, 0.25);
        return pow(saturate(1.0 - r * r), falloff);
    }

    if (kind == 4u) {
        // DashedStrip: stripe along local +X (length [-0.5, 0.5]) with anti-aliased side edges (Z) and dashes (X).
        float edgeZ = 0.5 - abs(localXZ.y);
        float aaZ = max(fwidth(edgeZ), 1e-4);
        float sideMask = saturate(edgeZ / aaZ);

        float repeat = max(sp.y, 1.0);
        float duty = clamp(sp.z, 0.05, 1.0);
        float phase = sp.w;
        float coordX = (localXZ.x + 0.5) * repeat + phase;
        float u = frac(coordX);
        float du = max(fwidth(coordX), 1e-4);
        float endFade = saturate((0.5 - abs(localXZ.x)) / max(fwidth(localXZ.x), 1e-4));
        if (duty >= 0.995) {
            return saturate(sideMask * endFade);
        }
        float rise = smoothstep(0.0, min(du, 0.12), u);
        float fall = 1.0 - smoothstep(duty - min(du, 0.12), duty, u);
        return saturate(sideMask * endFade * rise * fall);
    }

    return 0.0;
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
    float shapeMask = evaluateAnalyticalShape(localPos.xz, rec.shapeParams);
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

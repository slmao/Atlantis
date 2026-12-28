// Spec 0349 / ADR 0383: In-place depth-aware PremultipliedAlpha HDR composition (output = float4(inscatter, 1 - T)).
#include "volumetric_fog_common.slang"

[[vk::push_constant]] ConstantBuffer<VolumetricFogComposePush> push;

[[vk::binding(0, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(10, 0)]] StructuredBuffer<uint2> integratedFroxelGrid;

struct VertexInput { [[vk::location(0)]] float2 position; };

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    return float4(input.position, 0.0, 1.0);
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    uint3 dims = push.gridAndFrame.xyz;
    if (dims.x == 0u || dims.y == 0u || dims.z == 0u) {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    int2 px = int2(position.xy);
    float2 uv = position.xy * push.screenAndSky.xy;
    float hwDepth = sceneDepth.Load(int3(px, 0));

    float zNear = push.depthParams.x;
    float invLogRatio = push.depthParams.y;
    float affectSky = saturate(push.screenAndSky.z);
    float ditherScale = push.screenAndSky.w;

    float4 fogSample;
    if (hwDepth >= 0.999999) {
        if (affectSky <= 1e-4) {
            return float4(0.0, 0.0, 0.0, 0.0);
        }
        float3 uvw = float3(uv, (float(dims.z) - 0.5) / float(dims.z));
        fogSample = sampleFroxelTrilinear(integratedFroxelGrid, uvw, dims);
        fogSample.rgb *= affectSky;
        fogSample.a = lerp(1.0, clamp(fogSample.a, 0.0, 1.0), affectSky);
    } else {
        float viewZ = push.depthParams.w / (hwDepth + push.depthParams.z);
        if (!isfinite(viewZ) || viewZ <= 0.0) {
            return float4(0.0, 0.0, 0.0, 0.0);
        }
        float nearFade = saturate(viewZ / max(zNear, 1e-4));
        float sliceF = volFogDepthToSlice(viewZ, dims.z, zNear, invLogRatio);
        if (ditherScale > 0.0) {
            sliceF += (volFogIgn(position.xy, push.gridAndFrame.w) - 0.5) * ditherScale;
        }
        float w = clamp(sliceF / float(dims.z), 0.5 / float(dims.z), (float(dims.z) - 0.5) / float(dims.z));
        fogSample = sampleFroxelTrilinear(integratedFroxelGrid, float3(uv, w), dims);
        fogSample.rgb *= nearFade;
        fogSample.a = lerp(1.0, clamp(fogSample.a, 0.0, 1.0), nearFade);
    }

    if (!all(isfinite(fogSample))) {
        return float4(0.0, 0.0, 0.0, 0.0);
    }
    float transmittance = clamp(fogSample.a, 0.0, 1.0);
    // Hardware PremultipliedAlpha computes: src.rgb * 1 + dst.rgb * (1 - src.a) = inscatter + dst * T.
    return float4(max(fogSample.rgb, float3(0.0)), saturate(1.0 - transmittance));
}

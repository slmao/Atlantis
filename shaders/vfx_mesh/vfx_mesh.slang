// Spec 0290 R2 / ADR 0327 D3:
// Hardware-instanced 3D VFX mesh particles (Cube / Octahedron / Shard / Ring) with
// quaternion tumble rotation, non-uniform mesh scale, directional wrap+Lambert + Blinn-Phong glint,
// SH sky irradiance, and Premultiplied / Additive exponential height fog.

#include "../deferred_opaque_probe/camera.slang"
#include "../deferred_opaque_probe/diffuse_lighting.slang"
#include "../vfx_common/vfx_lighting.slang"

struct VfxMeshPush {
    // 1 = PremultipliedAlpha output (rgb * a, a); 0 = Additive output (rgb, a)
    uint premultiplyOutput;
    uint flags;
    uint pad0;
    uint pad1;
    // [0, 1] scene directional+SH lighting weight and height fog weight.
    float lightingInfluence;
    float fogInfluence;
    float pad2;
    float pad3;
};

[[vk::push_constant]]
ConstantBuffer<VfxMeshPush> push;

[[vk::binding(1, 0)]]
Sampler2D<float4> albedoTexture;

struct VertexInput {
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] float3 normal;
    [[vk::location(2)]] float2 uv;
    [[vk::location(3)]] float4 posScale;      // center.xyz + uniform particle size
    [[vk::location(4)]] float4 quatRot;       // normalized quaternion (x, y, z, w)
    [[vk::location(5)]] float4 rgbAlpha;      // linear HDR rgb * intensity + straight alpha
    [[vk::location(6)]] float4 meshScaleRim;  // meshScale.xyz + specular glint strength (.w)
    [[vk::location(7)]] float4 uvRect;        // atlas uvOffset.xy + uvScale.xy
};

struct Varying {
    float4 position : SV_Position;
    float2 atlasUv : TEXCOORD0;
    float4 rgbAlpha : TEXCOORD1;
    float3 worldPos : TEXCOORD2;
    float3 worldNormal : TEXCOORD3;
    float glintStrength : TEXCOORD4;
};

float3 rotateByQuat(float4 q, float3 v) {
    float3 t = 2.0 * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    float4 q = input.quatRot;
    float qLen = length(q);
    q = (qLen > 1e-5) ? (q / qLen) : float4(0.0, 0.0, 0.0, 1.0);

    float3 mScale = max(input.meshScaleRim.xyz, float3(1e-4, 1e-4, 1e-4));
    float3 localScaled = input.position * (mScale * input.posScale.w);
    float3 worldPos = input.posScale.xyz + rotateByQuat(q, localScaled);

    float3 invScaledNormal = input.normal / mScale;
    float nLen = length(invScaledNormal);
    float3 unitLocalNormal = (nLen > 1e-5) ? (invScaledNormal / nLen) : float3(0.0, 1.0, 0.0);
    float3 worldNormal = normalize(rotateByQuat(q, unitLocalNormal));

    output.position = mul(camera.projection, mul(camera.view, float4(worldPos, 1.0)));
    output.atlasUv = input.uvRect.xy + input.uv * input.uvRect.zw;
    output.rgbAlpha = input.rgbAlpha;
    output.worldPos = worldPos;
    output.worldNormal = worldNormal;
    output.glintStrength = saturate(input.meshScaleRim.w);
    return output;
}

[shader("fragment")]
float4 fragmentMain(Varying input) : SV_Target {
    float4 texSample = albedoTexture.Sample(input.atlasUv);
    float3 rgb = input.rgbAlpha.rgb * texSample.rgb;
    float alpha = saturate(input.rgbAlpha.a * texSample.a);
    if (alpha <= 1e-4) {
        discard;
    }
    rgb = applyVfxMeshLightingAndFogShared(rgb, input.worldPos, input.worldNormal, input.glintStrength,
                                           push.lightingInfluence, push.fogInfluence, push.premultiplyOutput);
    if (push.premultiplyOutput != 0u) {
        return float4(rgb * alpha, alpha);
    }
    return float4(rgb, alpha);
}

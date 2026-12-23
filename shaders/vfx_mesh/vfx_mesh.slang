// Spec 0290 R2 / ADR 0327 D3:
// Hardware-instanced 3D VFX mesh particles (Cube / Octahedron / Shard / Ring) with
// quaternion tumble rotation, non-uniform mesh scale, directional wrap+Lambert + Blinn-Phong glint,
// SH sky irradiance, and Premultiplied / Additive exponential height fog.

#include "../deferred_opaque_probe/camera.slang"
#include "../deferred_opaque_probe/diffuse_lighting.slang"

static const float kVfxMeshPi = 3.14159265;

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

float3 applyVfxMeshLightingAndFog(float3 rgb, float3 worldPos, float3 worldNormal, float glintStrength) {
    float li = saturate(push.lightingInfluence);
    if (li > 1e-4) {
        float3 N = normalize(worldNormal);
        float3 toCam = camera.cameraWorldPosition - worldPos;
        float toCamLen = length(toCam);
        float3 V = (toCamLen > 1e-4) ? (toCam / toCamLen) : float3(0.0, 0.0, 1.0);

        float3 sh = max(evaluateIrradianceSH(N), float3(0.0, 0.0, 0.0)) / kVfxMeshPi;
        float shSum = sh.r + sh.g + sh.b;
        float hemi = saturate(N.y * 0.5 + 0.5);
        float3 ambient = (shSum > 1e-4) ? sh : lerp(float3(0.08, 0.09, 0.11), float3(0.24, 0.27, 0.32), hemi);

        float3 directDiff = float3(0.0, 0.0, 0.0);
        float3 directSpec = float3(0.0, 0.0, 0.0);
        uint lightCount = min(camera.directionalLightCount, 4u);
        for (uint i = 0u; i < lightCount; ++i) {
            float3 L = normalize(-camera.directionalLights[i].direction);
            float3 lightRadiance = camera.directionalLights[i].color * camera.directionalLights[i].intensity;
            float ndotl = saturate(dot(N, L));
            float wrapNoL = saturate(dot(N, L) * 0.5 + 0.5);
            float diff = lerp(wrapNoL, ndotl, 0.65);
            directDiff += lightRadiance * (diff / kVfxMeshPi);

            float3 H = normalize(L + V);
            float spec = pow(saturate(dot(N, H)), 24.0) * glintStrength * 0.30;
            directSpec += lightRadiance * spec;
        }
        rgb = rgb * lerp(float3(1.0, 1.0, 1.0), ambient + directDiff, li) + directSpec * li;
    }

    float fi = saturate(push.fogInfluence);
    if (fi > 1e-4 && camera.fog.density > 0.0) {
        float fog = saturate(heightFogAmount(worldPos) * fi);
        if (push.premultiplyOutput != 0u) {
            rgb = lerp(rgb, camera.fog.color, fog);
        } else {
            rgb *= (1.0 - fog);
        }
    }
    return rgb;
}

[shader("fragment")]
float4 fragmentMain(Varying input) : SV_Target {
    float4 texSample = albedoTexture.Sample(input.atlasUv);
    float3 rgb = input.rgbAlpha.rgb * texSample.rgb;
    float alpha = saturate(input.rgbAlpha.a * texSample.a);
    if (alpha <= 1e-4) {
        discard;
    }
    rgb = applyVfxMeshLightingAndFog(rgb, input.worldPos, input.worldNormal, input.glintStrength);
    if (push.premultiplyOutput != 0u) {
        return float4(rgb * alpha, alpha);
    }
    return float4(rgb, alpha);
}

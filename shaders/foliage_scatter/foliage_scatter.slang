// Spec 0341 / ADR 0375: Single-draw GPU-instanced procedural multi-blade tuft shader (Deferred class 6.0 + Forward).

#include "../deferred_opaque_probe/camera.slang"
#include "../deferred_opaque_probe/records.slang"
#include "foliage_scatter_common.slang"

[[vk::push_constant]] ConstantBuffer<FoliageScatterPushConstants> foliage;
[[vk::binding(9, 0)]] StructuredBuffer<FoliageInstanceGpu> instances;

struct VertexInput {
    [[vk::location(0)]] float3 localPos;
    [[vk::location(1)]] float2 uv;
    [[vk::location(2)]] float3 localNormal;
};

struct Varying {
    float4 position : SV_Position;
    float3 worldPosition;
    float3 worldNormal;
    float3 albedo;
    float2 aoRough;
};

[shader("vertex")]
Varying vertexMain(VertexInput input, uint instanceId : SV_VulkanInstanceID) {
    FoliageInstanceGpu inst = instances[instanceId];
    float width = float(inst.sizePacked & 0xFFFFu) * 0.0001;
    float height = float(inst.sizePacked >> 16u) * 0.0001;
    uint style = inst.styleMetaPacked & 3u;
    float roughness = float((inst.styleMetaPacked >> 2u) & 0xFFu) * (1.0 / 255.0);
    float windPhase = float((inst.styleMetaPacked >> 10u) & 0xFFu) * (6.2831853 / 255.0);
    float leanAmt = (float((inst.styleMetaPacked >> 26u) & 0x3Fu) * (1.0 / 63.0) - 0.5) * 0.32;

    float4 rootCol = foliageUnpackUnorm8x4(inst.rootColorRgba8);
    float4 tipCol = foliageUnpackUnorm8x4(inst.tipColorRgba8);
    float windAmp = tipCol.a * 2.0 * max(foliage.shadingParams.w, 0.0);

    float t = saturate(input.uv.y);
    float3 p = input.localPos;

    // Shape blade geometry per style (0=meadow tuft, 1=tall slender reed, 2=broad weed, 3=wheat stalk).
    float wScale = (style == 1u) ? 0.72 : ((style == 2u) ? 1.18 : ((style == 3u) ? 0.68 : 1.0));
    float bendFactor = (style == 1u) ? 0.28 : ((style == 2u) ? 0.42 : ((style == 3u) ? 0.46 : 0.30));
    p.x *= width * wScale;
    p.z *= width * wScale;
    p.y *= height;

    // Natural outward radial arch + gentle per-tuft lean (roots pinned at t=0).
    float2 radial = float2(input.localPos.x, input.localPos.z);
    float radLen = length(radial);
    float2 outDir = (radLen > 1e-4) ? (radial / radLen) : float2(1.0, 0.0);
    float arch = t * t * height * bendFactor;
    p.xz += outDir * arch + float2(leanAmt * height * t * t, leanAmt * 0.5 * height * t * t);
    if (style == 3u && t > 0.65) {
        float droop = (t - 0.65) / 0.35;
        p.y -= droop * droop * height * 0.14;
    }

    float c = cos(inst.yaw);
    float s = sin(inst.yaw);
    float3 rotP = float3(c * p.x - s * p.z, p.y, s * p.x + c * p.z);
    float3 worldPos = inst.worldPos + rotP;

    // Synchronized traveling wind waves from global WindHost (CameraUniform.vegetationWind).
    float windScaleH = max(camera.vegetationWind.params.w, 1.0);
    float3 windLocal = float3(0.0, t * windScaleH, 0.0);
    worldPos = applyVegetationWind(worldPos, windLocal, inst.worldPos, camera.vegetationWind,
                                   windAmp * clamp(height, 0.25, 1.6), 0.0, 1.35);
    float flutter = sin(camera.vegetationWind.directionStrengthTime.w * 4.2 + windPhase +
                        worldPos.x * 1.7 + worldPos.z * 1.3) *
                    camera.vegetationWind.directionStrengthTime.z * windAmp * 0.14;
    worldPos.xz += camera.vegetationWind.directionStrengthTime.xy * (flutter * t * t);

    float3 rotN = normalize(float3(c * input.localNormal.x - s * input.localNormal.z, input.localNormal.y,
                                   s * input.localNormal.x + c * input.localNormal.z));

    float rootAo = clamp(foliage.shadingParams.z, 0.1, 1.0);
    float ao = lerp(rootAo, 1.0, smoothstep(0.0, 0.65, t));
    float3 albedo = lerp(rootCol.rgb, tipCol.rgb, smoothstep(0.05, 0.90, t));

    Varying outV;
    outV.position = mul(camera.projection, mul(camera.view, float4(worldPos, 1.0)));
    outV.worldPosition = worldPos;
    outV.worldNormal = rotN;
    outV.albedo = albedo;
    outV.aoRough = float2(ao, clamp(roughness, 0.25, 1.0));
    return outV;
}

float3 evaluateFoliageDoubleSidedNormal(float3 rawNormal, bool frontFacing, float upBias) {
    float3 n = normalize(rawNormal);
    if (!frontFacing) n.xz = -n.xz;
    n.y = max(abs(n.y), 0.35);
    return normalize(lerp(normalize(n), float3(0.0, 1.0, 0.0), clamp(upBias, 0.0, 1.0)));
}

#if ATLANTIS_FOLIAGE_DEFERRED
[shader("fragment")]
OpaqueRecords fragmentMain(Varying input, bool frontFacing : SV_IsFrontFace) {
    float3 n = evaluateFoliageDoubleSidedNormal(input.worldNormal, frontFacing, foliage.shadingParams.y);
    return {
        float4(input.albedo, input.aoRough.x),
        float4(encodeOctahedralNormal(n), input.aoRough.y, 0.0),
        float4(0.0, 0.0, 0.0, foliage.shadingParams.x),
    };
}
#else
[shader("fragment")]
float4 fragmentMain(Varying input, bool frontFacing : SV_IsFrontFace) : SV_Target {
    float3 n = evaluateFoliageDoubleSidedNormal(input.worldNormal, frontFacing, foliage.shadingParams.y);
    float3 lightDir = (camera.directionalLightCount > 0u) ? normalize(-camera.directionalLights[0].direction)
                                                          : normalize(foliage.forwardSunDir.xyz);
    float3 lightCol = (camera.directionalLightCount > 0u)
                          ? (camera.directionalLights[0].color * camera.directionalLights[0].intensity)
                          : float3(foliage.forwardSunDir.w);
    float ndotl = max(dot(n, lightDir), 0.0);
    float backLit = max(dot(-n, lightDir), 0.0) * 0.28;
    float3 amb = max(camera.irradianceSh[0].rgb * 0.282095, float3(0.08)) * input.aoRough.x;
    float3 color = input.albedo * ((ndotl + backLit) * lightCol * 0.3183099 + amb);
    // Spec 0360 / ADR 0394 D3: Forward foliage backlit SSS with cloud shadow modulation.
    float foliageTranslucency = camera.skyAtmosphere.cloudParams1.w;
    if (foliageTranslucency > 1e-4) {
        float3 viewDir = normalize(camera.cameraWorldPosition - input.worldPosition);
        float3 backH = normalize(lightDir + n * 0.45);
        float viewBack = pow(saturate(dot(viewDir, -backH)), 3.2);
        float wrapBack = saturate(dot(-n, lightDir) * 0.65 + 0.35);
        float cloudVis = evaluateCloudShadowFactor(input.worldPosition, lightDir, camera.skyAtmosphere);
        float3 leafTint = input.albedo * float3(1.18, 1.24, 0.72);
        color += leafTint * (foliageTranslucency * 0.3183099 * (viewBack * 0.72 + wrapBack * 0.28) * cloudVis) * lightCol;
    }
    if (camera.fog.density > 0.0) {
        float dist = length(input.worldPosition - camera.cameraWorldPosition);
        float h = max(input.worldPosition.y - camera.fog.height, 0.0);
        float f = clamp(1.0 - exp(-camera.fog.density * dist * exp(-camera.fog.heightFalloff * h)), 0.0,
                        camera.fog.maxOpacity);
        float3 fogColor = applyFogSunInscattering(
            camera.fog.color, input.worldPosition, camera.cameraWorldPosition,
            camera.directionalLightCount, camera.directionalLights[0].direction,
            camera.directionalLights[0].color, camera.fog.sunInscatter);
        color = lerp(color, fogColor, f);
    }
    return float4(color, 1.0);
}
#endif

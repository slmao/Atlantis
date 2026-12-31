// Spec 0349 / ADR 0383: Froxel scattering/extinction injection (CSM sun, Point/Spot/Area beams, WorldProbe GI, temporal).
#define ATLANTIS_COMPUTE_SHADOW_ONLY 1
#define ATLANTIS_LOCAL_SHADOW_BINDING 2

#include "../deferred_opaque_probe/camera.slang"

[[vk::binding(1, 0)]] Sampler2D<float> shadowMapSampler;

#include "../common/directional_shadow.slang"
#include "../common/local_shadow.slang"
#include "volumetric_fog_common.slang"
#include "../diffuse_gi/roma_trace.slang"
#include "../common/local_light_area.slang"

[[vk::binding(3, 0)]] StructuredBuffer<VolumetricFogParams> fogParamsBuf;
[[vk::binding(4, 0)]] StructuredBuffer<WorldProbeParams> probeParamsBuf;
[[vk::binding(5, 0)]] StructuredBuffer<WorldProbeSlot> probeSlots;
[[vk::binding(6, 0)]] StructuredBuffer<uint2> prevScatteringGrid;
[[vk::binding(7, 0)]] RWStructuredBuffer<uint2> currScatteringGrid;
[[vk::binding(8, 0)]] StructuredBuffer<uint> bomWords;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    VolumetricFogParams fp = fogParamsBuf[0];
    uint3 dims = fp.gridAndFrame.xyz;
    if (tid.x >= dims.x || tid.y >= dims.y || tid.z >= dims.z) return;

    float zNear = fp.projParams.z;
    float invLogRatio = fp.projParams.w;
    float zFar = fp.camPosAndMaxDist.w;
    uint flags = fp.flagsAndSlots.x;
    float temporalBlend = fp.scalesAndTemporal.z;

    // Sub-froxel Z jitter eliminates shadow-edge slicing; disabled when temporalBlend == 0 for determinism.
    float jitterZ = (temporalBlend > 0.0) ? (volFogIgn(float2(tid.xy), fp.gridAndFrame.w) - 0.5) : 0.0;
    float sliceCenter = clamp(float(tid.z) + 0.5 + jitterZ, 0.05, float(dims.z) - 0.05);
    float viewZ = volFogSliceToDepth(sliceCenter, dims.z, zNear, zFar);

    float2 uv = (float2(tid.xy) + 0.5) / float2(dims.xy);
    float2 ndc = uv * 2.0 - 1.0;
    float3 viewPos = float3(ndc.x * fp.projParams.x * viewZ, ndc.y * fp.projParams.y * viewZ, -viewZ);
    float3 relWorld = mul(transpose((float3x3)fp.currView), viewPos);
    float3 worldPos = fp.camPosAndMaxDist.xyz + relWorld;
    float3 viewDir = normalize(relWorld);  // camera -> froxel

    float heightAbove = max(worldPos.y - fp.heightAndPhase.x, 0.0);
    float heightFactor = exp(-max(fp.heightAndPhase.y, 0.0) * heightAbove);
    float sigmaT = max(fp.albedoAndDensity.w * heightFactor, 0.0);
    float3 sigmaS = fp.albedoAndDensity.rgb * sigmaT;

    float3 lighting = float3(0.0);
    float g = fp.heightAndPhase.z;

    if (sigmaT > 1e-6) {
        // 1. Directional sun scattering + 4-cascade CSM shadow visibility (volumetric god-rays).
        float sunScale = fp.scalesAndTemporal.x;
        if (sunScale > 0.0 && camera.directionalLightCount > 0u) {
            DirectionalLightGpu sun = camera.directionalLights[0];
            if (sun.intensity > 0.0) {
                float3 toSun = normalize(-sun.direction);
                float vis = ((flags & kVolFogFlagHasShadowMap) != 0u)
                                ? computeShadowFactorNoDeriv(worldPos, float3(0.0, 0.0, 0.0), 1.0)
                                : 1.0;
                float phase = volFogPhaseHG(dot(viewDir, toSun), g);
                lighting += sun.color * (sun.intensity * vis * phase * sunScale);
            }
        }

        // 2. Local Point & Spot light volumetric beams + local 6-face point shadow atlas.
        float localScale = fp.scalesAndTemporal.y;
        if (localScale > 0.0) {
            uint ptCount = min(camera.pointLightCount, 64u);
            uint shadowSlot = ((flags & kVolFogFlagHasLocalShadow) != 0u) ? camera._pad1.x : 0u;
            for (uint i = 0u; i < ptCount; ++i) {
                PointLightGpu pt = camera.pointLights[i];
                if (pt.intensity <= 0.0 || pt.range <= 1e-4) continue;
                float3 toLight = pt.position - worldPos;
                float distSq = dot(toLight, toLight);
                float rangeSq = pt.range * pt.range;
                if (distSq >= rangeSq) continue;

                float dist = max(sqrt(distSq), 1e-4);
                float3 lDir = toLight / dist;
                float r2 = distSq / rangeSq;
                float win = saturate(1.0 - r2 * r2);
                float atten = (win * win) / (distSq + 0.05);
                if (camera.spotCones[i].packedCones != 0u) {
                    atten *= evaluateSpotAttenuation(camera.spotCones[i], lDir);
                    if (atten <= 1e-5) continue;
                }
                if (shadowSlot != 0u) {
                    atten *= pointShadowVisibility(shadowSlot, i, worldPos - pt.position, float3(0.0, 0.0, 0.0),
                                                   pt.range, 1.0);
                    if (atten <= 1e-5) continue;
                }
                float phase = volFogPhaseHG(dot(viewDir, lDir), g);
                lighting += pt.color * (pt.intensity * atten * phase * localScale);
            }

            // 3. Analytic rectangular Area Lights (Wave 15B / 16A coupling + Spec 0365 / ADR 0398 D1 BOM-DDA occlusion).
            if ((flags & kVolFogFlagHasWorldProbe) != 0u) {
                WorldProbeParams wp = probeParamsBuf[0];
                uint areaCount = activeAreaLightCount(wp);
                if (areaCount > 0u) {
                    bool hasBom = (flags & kVolFogFlagHasBom) != 0u;
                    uint bomN = max(wp.romaInfo.x, 1u);
                    uint bomWpc = max(wp.romaInfo.y, 1u);
                    float3 nearCenter = wp.volumeCenterAndHalf.xyz;
                    float3 nearHalf = (wp.volumeHalfExtentsAndBeta.x > 0.0) ? wp.volumeHalfExtentsAndBeta.xyz
                                                                            : float3(wp.volumeCenterAndHalf.w);
                    float3 nearCell = (2.0 * nearHalf) / float(bomN);
                    float nearCellH = max(max(nearCell.x, nearCell.y), nearCell.z);
                    for (uint ai = 0u; ai < areaCount; ++ai) {
                        AreaLightGpu al = loadAreaLight(probeParamsBuf, ai);
                        uint aFlags = asuint(al.colorAndFlags.w);
                        if ((aFlags & kAreaLightFlagAffectDirect) == 0u) continue;
                        float3 cardN;
                        float sideDot;
                        float3 closestPt;
                        float wRange;
                        if (!evaluateAreaLightRangeAndSide(al, worldPos, cardN, sideDot, closestPt, wRange)) continue;
                        float3 toCard = closestPt - worldPos;
                        float dSq = dot(toCard, toCard);
                        float d = max(sqrt(dSq), 1e-3);
                        float3 lDir = toCard / d;
                        float emitCos = ((aFlags & kAreaLightFlagTwoSided) != 0u)
                                            ? abs(dot(cardN, -lDir))
                                            : max(dot(cardN, -lDir), 0.0);
                        if (emitCos <= 1e-4) continue;
                        if (hasBom) {
                            float3 shadowTarget = al.centerAndHalfW.xyz;
                            if (temporalBlend > 0.0) {
                                float2 jp = float2(tid.xy) + float2(float(tid.z * 17u + ai * 31u),
                                                                    float(tid.z * 29u + ai * 13u));
                                float ju = volFogIgn(jp, fp.gridAndFrame.w) * 2.0 - 1.0;
                                float jv = volFogIgn(jp + float2(37.0, 71.0), fp.gridAndFrame.w) * 2.0 - 1.0;
                                shadowTarget += al.rightAndHalfH.xyz * (ju * al.centerAndHalfW.w) +
                                                al.upAndRange.xyz * (jv * al.rightAndHalfH.w);
                            }
                            float3 shadowStart = worldPos + lDir * (0.75 * nearCellH);
                            if (traceAreaLightBomShadow(bomWords, nearCenter, nearHalf, bomN, bomWpc,
                                                        shadowStart, shadowTarget, 1.35 * nearCellH, 48u) <= 0.0) {
                                continue;
                            }
                        }
                        float halfW = al.centerAndHalfW.w;
                        float halfH = al.rightAndHalfH.w;
                        float area = 4.0 * halfW * halfH;
                        float solidApprox = area / (dSq + 0.25 * (halfW * halfW + halfH * halfH) + 0.05);
                        float phase = volFogPhaseHG(dot(viewDir, lDir), g);
                        lighting += al.colorAndFlags.rgb * (wRange * solidApprox * emitCos * phase * localScale);
                    }
                }
            }
        }

        // 4. Dual-cascade WorldProbe GI coupling (falls back to spherical-harmonic sky ambient outside/off).
        float giScale = fp.heightAndPhase.w;
        if (giScale > 0.0) {
            float3 skyAmbIrr = ((flags & kVolFogFlagBlackSky) == 0u)
                                   ? max(camera.irradianceSh[0].rgb * 0.282095, float3(0.0))
                                   : float3(0.0);
            float3 giIrr = skyAmbIrr;
            if ((flags & kVolFogFlagHasWorldProbe) != 0u) {
                float4 volGi = evaluateWorldProbeVolumetricDualCascade(probeParamsBuf, probeSlots, worldPos, -viewDir,
                                                                       0.5);
                float3 fallbackAmb = skyAmbIrr;
                if (volGi.a < 0.999 && (probeParamsBuf[0].surfaceCacheInfo.w & kWorldProbeFlagHasFarField) != 0u) {
                    FarFieldSkyGiSample ff = evaluateFarFieldSkyGi(probeParamsBuf, probeSlots, worldPos,
                                                                   float3(0.0, 1.0, 0.0), false);
                    fallbackAmb = skyAmbIrr * lerp(1.0, ff.skyVis, ff.weight) + ff.bounceIrr * ff.weight;
                }
                giIrr = lerp(fallbackAmb, max(volGi.rgb, float3(0.0)), saturate(volGi.a));
            }
            // Isotropic phase 1/(4*pi) converts hemispherical irradiance to scattered volumetric radiance.
            lighting += giIrr * (giScale / (4.0 * kRomaPi));
        }
    }

    float3 scatterRadiance = lighting * sigmaS + fp.ambientEmissionAndPad.rgb * sigmaT;
    float4 currVal = float4(max(scatterRadiance, float3(0.0)), sigmaT);
    if (!all(isfinite(currVal))) currVal = float4(0.0);

    // 5. Temporal reprojection using unjittered froxel center so jittered shadow edges converge smoothly.
    if ((flags & kVolFogFlagHistoryValid) != 0u && temporalBlend > 0.0) {
        float unjitZ = volFogSliceToDepth(float(tid.z) + 0.5, dims.z, zNear, zFar);
        float3 unjitView = float3(ndc.x * fp.projParams.x * unjitZ, ndc.y * fp.projParams.y * unjitZ, -unjitZ);
        float3 unjitWorld = fp.camPosAndMaxDist.xyz + mul(transpose((float3x3)fp.currView), unjitView);
        float4 prevClip = mul(fp.prevViewProj, float4(unjitWorld, 1.0));
        if (prevClip.w > zNear && prevClip.w < zFar) {
            float2 prevUv = (prevClip.xy / prevClip.w) * 0.5 + 0.5;
            if (all(prevUv >= float2(0.0)) && all(prevUv <= float2(1.0))) {
                float prevSlice = volFogDepthToSlice(prevClip.w, dims.z, zNear, invLogRatio);
                float3 prevUvw = float3(prevUv, prevSlice / float(dims.z));
                float4 prevVal = sampleFroxelTrilinear(prevScatteringGrid, prevUvw, dims);
                if (all(isfinite(prevVal))) {
                    currVal = lerp(currVal, max(prevVal, float4(0.0)), temporalBlend);
                }
            }
        }
    }

    currScatteringGrid[volFogIndex(tid.x, tid.y, tid.z, dims)] = packHalf4(currVal);
}

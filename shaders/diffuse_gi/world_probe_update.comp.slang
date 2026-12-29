#include "roma_common.slang"
#include "roma_trace.slang"
#if !WORLD_PROBE_SURFACE_CACHE
#include "surface_radiance_cornell.slang"
#endif

#if WORLD_PROBE_SURFACE_CACHE
[[vk::binding(0, 0)]] SamplerCube skyEnvCube;
[[vk::binding(1, 0)]] StructuredBuffer<WorldProbeParams> paramsBuf;
[[vk::binding(2, 0)]] StructuredBuffer<RomaAxisGpu> axes;
[[vk::binding(3, 0)]] StructuredBuffer<uint> bomWords;
[[vk::binding(4, 0)]] StructuredBuffer<uint> romaWords;
[[vk::binding(5, 0)]] StructuredBuffer<uint> columnOffsets;
[[vk::binding(6, 0)]] StructuredBuffer<SurfaceVoxelStatic> surfaceStatic;
[[vk::binding(7, 0)]] StructuredBuffer<uint> surfaceLitRadiance;
[[vk::binding(8, 0)]] StructuredBuffer<WorldProbeSlot> prevSlots;
[[vk::binding(9, 0)]] RWStructuredBuffer<WorldProbeSlot> currSlots;
#else
[[vk::binding(0, 0)]] StructuredBuffer<WorldProbeParams> paramsBuf;
[[vk::binding(1, 0)]] StructuredBuffer<RomaAxisGpu> axes;
[[vk::binding(2, 0)]] StructuredBuffer<uint> romaWords;
[[vk::binding(3, 0)]] StructuredBuffer<CornellRectGpu> surfaceRects;
[[vk::binding(4, 0)]] StructuredBuffer<uint2> surfaceAtlas;
[[vk::binding(5, 0)]] StructuredBuffer<WorldProbeSlot> prevSlots;
[[vk::binding(6, 0)]] RWStructuredBuffer<WorldProbeSlot> currSlots;
#endif

groupshared float4 gRayRadianceAndValid[32];  // rgb = Lhit, w = valid (1 valid, 0 invalid/outside)
groupshared float4 gRayDirAndDist[32];        // xyz = rayDir, w = normalized distance s in [0, 1]
groupshared float gRaySkyEscape[32];          // 1.0 if ray escaped to sky environment, 0.0 on geometry hit
groupshared uint gSkyVis6[6];                 // Spec 0320: 5-bit sky visibility per cube face (+X,-X,+Y,-Y,+Z,-Z)
groupshared float4 gSlotPosAndFlags;
groupshared uint4 gSlotMeta;  // x = srcSlotIndex, y = prevFlags, z = isActive, w = hasHistory

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 localId : SV_GroupThreadID) {
    WorldProbeParams params = paramsBuf[0];
    uint slotIndex = groupId.x;
    if (slotIndex >= params.gridDimsAndTotal.w) return;

#if WORLD_PROBE_SURFACE_CACHE
    uint slotOffset = params.romaInfo.w;
#else
    uint slotOffset = 0u;
#endif
    uint globalSlot = slotOffset + slotIndex;

    uint tid = localId.x;
    bool carryOverRefresh = (params.surfaceCacheInfo.w & 2u) != 0u;
    if (tid == 0u) {
        uint srcIdx = globalSlot;
        float4 posFlags = prevSlots[globalSlot].posAndFlags;
        uint pFlags = asuint(posFlags.w);
        bool active = (pFlags & 1u) != 0u;
        bool hist = (pFlags & 2u) != 0u && (prevSlots[globalSlot].state.y == params.frameState.y);

        if (carryOverRefresh) {
            // Spec 0270 / ADR 0307 D2: fresh slot positions reside in currSlots; carry over converged prevSlots[g + dCell].
            posFlags = currSlots[globalSlot].posAndFlags;
            pFlags = asuint(posFlags.w);
            active = (pFlags & 1u) != 0u;
            hist = false;
            int3 dims = int3(params.gridDimsAndTotal.xyz);
            if (active && dims.x > 0 && dims.y > 0 && dims.z > 0) {
                int gx = int(slotIndex % uint(dims.x));
                int gy = int((slotIndex / uint(dims.x)) % uint(dims.y));
                int gz = int(slotIndex / uint(dims.x * dims.y));
                int3 oldG = int3(gx, gy, gz) + decodeProbeScrollShift(params.surfaceCacheInfo.w);
                if (oldG.x >= 0 && oldG.y >= 0 && oldG.z >= 0 &&
                    oldG.x < dims.x && oldG.y < dims.y && oldG.z < dims.z) {
                    uint candIdx = slotOffset + uint(oldG.x + dims.x * (oldG.y + dims.y * oldG.z));
                    float4 oldPosFlags = prevSlots[candIdx].posAndFlags;
                    uint oldFlags = asuint(oldPosFlags.w);
                    float spacing = max(params.gridOriginAndSpacing.w, 1e-4);
                    if ((oldFlags & 3u) == 3u && prevSlots[candIdx].state.y == params.frameState.y &&
                        length(oldPosFlags.xyz - posFlags.xyz) < 0.35 * spacing) {
                        srcIdx = candIdx;
                        hist = true;
                    }
                }
            }
        }
        gSlotPosAndFlags = posFlags;
        gSlotMeta = uint4(srcIdx, pFlags, active ? 1u : 0u, hist ? 1u : 0u);
    }

    GroupMemoryBarrierWithGroupSync();

    uint srcSlotIndex = gSlotMeta.x;
    uint prevFlags = gSlotMeta.y;
    bool isActive = gSlotMeta.z != 0u;
    bool hasHistory = gSlotMeta.w != 0u;
    float4 slotPosAndFlags = gSlotPosAndFlags;

    uint stride = max(params.frameState.z, 1u);
    bool shouldUpdate = isActive && (carryOverRefresh || ((slotIndex % stride) == (params.frameState.w % stride)));

    if (!shouldUpdate) {
        if (carryOverRefresh) {
            // Inactive slot on refresh/scroll: zero irradiance/moments so stale history never leaks.
            if (tid < 36u) currSlots[globalSlot].irradiance[tid] = uint2(0u, 0u);
            currSlots[globalSlot].distanceMoments[tid] = packHalf2(float2(1.0, 1.0));
            if (tid == 0u) {
                currSlots[globalSlot].posAndFlags = float4(slotPosAndFlags.xyz, asfloat(prevFlags & ~2u));
                currSlots[globalSlot].state = uint4(params.frameState.x, params.frameState.y, 0u, 0u);
            }
        } else {
            // Preserve untouched slots across ping-pong swap.
            if (tid < 36u) currSlots[globalSlot].irradiance[tid] = prevSlots[globalSlot].irradiance[tid];
            currSlots[globalSlot].distanceMoments[tid] = prevSlots[globalSlot].distanceMoments[tid];
            if (tid == 0u) {
                currSlots[globalSlot].posAndFlags = slotPosAndFlags;
                currSlots[globalSlot].state = prevSlots[globalSlot].state;
            }
        }
        return;
    }

    float3 probePos = slotPosAndFlags.xyz;
    float dMax = max(params.probeTuning.x, 1e-3);
    float constOverride = params.biasAndTemporal.w;

    if (tid < 32u) {
        uint axisIndex = tid >> 1u;
        int signDir = ((tid & 1u) == 0u) ? 1 : -1;
        RomaAxisGpu axis = axes[axisIndex];
        float3 dir = axis.wAndDw.xyz * float(signDir);

        float3 rad = float3(0.0);
        float valid = 1.0;
        float normDist = 1.0;
        float skyEsc = 0.0;

        if (constOverride >= 0.0) {
            rad = float3(constOverride);
            normDist = 1.0;
        } else {
#if WORLD_PROBE_SURFACE_CACHE
            float3 halfExtents = params.volumeHalfExtentsAndBeta.x > 0.0 ? params.volumeHalfExtentsAndBeta.xyz
                                                                         : float3(axis.centerAndHalf.w);
            RomaTraceHit hit = (params.surfaceCacheInfo.z != 0u)
                ? traceBomDda(bomWords, axis.centerAndHalf.xyz, halfExtents, params.romaInfo.x, params.romaInfo.y,
                              probePos, dir)
                : traceRomaAxis(romaWords, axis, axisIndex, params.romaInfo.x, params.romaInfo.y, probePos, signDir);
            if (hit.status == kTraceHit) {
                float4 s = evaluateSurfaceCacheHit(params, axis, hit, signDir, dir, bomWords, columnOffsets,
                                                   surfaceStatic, surfaceLitRadiance);
                rad = s.rgb;
                valid = s.a;
                normDist = saturate(hit.tWorld / dMax);
            } else if (hit.status == kTraceEscape) {
                float3 skyRad = (params.surfaceCacheInfo.y != 0u) ? max(skyEnvCube.SampleLevel(dir, 0.0).rgb, float3(0.0))
                                                                  : float3(0.0);
                float escSky = (params.surfaceCacheInfo.y != 0u) ? 1.0 : 0.0;
                if (slotOffset == 0u && (params.surfaceCacheInfo.w & 4u) != 0u) {
                    rad = evaluateNearToFarContinuation(prevSlots, paramsBuf[1], params.gridDimsAndTotal.w, probePos,
                                                        dir, axis.centerAndHalf.xyz, halfExtents, skyRad);
                } else if ((params.surfaceCacheInfo.w & kWorldProbeFlagHasFarField) != 0u) {
                    float ffEsc = 1.0;
                    rad = evaluateFarFieldRayEscape(paramsBuf, prevSlots, probePos, dir, skyRad, ffEsc);
                    escSky *= ffEsc;
                } else {
                    rad = skyRad;
                }
                valid = 1.0;
                normDist = 1.0;
                skyEsc = escSky;
            } else {
                rad = float3(0.0);
                valid = 0.0;
                normDist = 1.0;
            }
#else
            RomaTraceHit hit = traceRomaAxis(romaWords, axis, axisIndex, params.romaInfo.x,
                                             params.romaInfo.y, probePos, signDir);
            if (hit.status == kTraceHit) {
                SurfaceRadianceSample s = evaluateCornellHitRadiance(
                    params, surfaceRects, surfaceAtlas, probePos, dir, hit.tWorld);
                rad = s.radiance;
                valid = s.confidence > 0.0 ? s.confidence : 0.0;
                normDist = saturate(hit.tWorld / dMax);
            } else if (hit.status == kTraceEscape) {
                // Cornell black environment: true escape contributes literal zero radiance and s = 1.
                rad = float3(0.0);
                valid = 1.0;
                normDist = 1.0;
                skyEsc = (params.surfaceCacheInfo.y != 0u) ? 1.0 : 0.0;
            } else {
                rad = float3(0.0);
                valid = 0.0;
                normDist = 1.0;
            }
#endif
        }
        gRayRadianceAndValid[tid] = float4(rad, valid);
        gRayDirAndDist[tid] = float4(dir, normDist);
        gRaySkyEscape[tid] = skyEsc;
    }

    GroupMemoryBarrierWithGroupSync();

    float hHist = hasHistory ? saturate(params.biasAndTemporal.z) : 0.0;

    // Threads 0..35 convolve 6x6 octahedral irradiance in FP32.
    if (tid < 36u) {
        uint ix = tid % 6u;
        uint iy = tid / 6u;
        float2 uv = (float2(float(ix), float(iy)) + 0.5) / 6.0;
        float3 normal = octDecode(uv);

        float3 sumRad = float3(0.0);
        float sumW = 0.0;
        float sumTotalW = 0.0;
        for (uint r = 0u; r < 32u; ++r) {
            float3 rayDir = gRayDirAndDist[r].xyz;
            float ndw = max(dot(normal, rayDir), 0.0);
            if (ndw <= 0.0) continue;
            sumTotalW += ndw;
            float valid = gRayRadianceAndValid[r].w;
            float w = ndw * valid;
            sumRad += gRayRadianceAndValid[r].rgb * w;
            sumW += w;
        }

        float coverage = sumTotalW > 1e-6 ? saturate(sumW / sumTotalW) : 0.0;
        float3 newIrr = sumW > 1e-6 ? (kRomaPi * sumRad / sumW) : float3(0.0);
        float4 oldVal = hasHistory ? unpackHalf4(prevSlots[srcSlotIndex].irradiance[tid]) : float4(0.0);
        float3 blendedIrr = lerp(newIrr, oldVal.rgb, hHist);
        float blendedConf = lerp(coverage, oldVal.a, hHist);
        if (!all(isfinite(blendedIrr))) blendedIrr = float3(0.0);
        currSlots[globalSlot].irradiance[tid] = packHalf4(float4(max(blendedIrr, float3(0.0)), saturate(blendedConf)));
    } else if (tid < 42u) {
        // Spec 0320: threads 36..41 compute 6-face directional sky visibility in parallel while idle.
        uint face = tid - 36u;
        float3 faceDir = (face == 0u) ? float3(1.0, 0.0, 0.0)
                       : (face == 1u) ? float3(-1.0, 0.0, 0.0)
                       : (face == 2u) ? float3(0.0, 1.0, 0.0)
                       : (face == 3u) ? float3(0.0, -1.0, 0.0)
                       : (face == 4u) ? float3(0.0, 0.0, 1.0)
                                      : float3(0.0, 0.0, -1.0);
        float sumEsc = 0.0;
        float sumW = 0.0;
        for (uint r = 0u; r < 32u; ++r) {
            float ndw = max(dot(faceDir, gRayDirAndDist[r].xyz), 0.0);
            float w = ndw * gRayRadianceAndValid[r].w;
            sumEsc += gRaySkyEscape[r] * w;
            sumW += w;
        }
        float skyVis = sumW > 1e-6 ? saturate(sumEsc / sumW) : 0.0;
        uint oldStateW = hasHistory ? prevSlots[srcSlotIndex].state.w : 0u;
        if (hasHistory && ((oldStateW & (1u << 30u)) != 0u)) {
            float oldVis = float((oldStateW >> (face * 5u)) & 31u) / 31.0;
            skyVis = lerp(skyVis, oldVis, hHist);
        }
        gSkyVis6[face] = uint(round(saturate(skyVis) * 31.0)) & 31u;
    }

    // All 64 threads convolve 8x8 octahedral normalized distance moments in FP32.
    {
        uint ix = tid % 8u;
        uint iy = tid / 8u;
        float2 uv = (float2(float(ix), float(iy)) + 0.5) / 8.0;
        float3 octDir = octDecode(uv);
        float exponent = max(params.probeTuning.y, 1.0);

        float sumS = 0.0;
        float sumS2 = 0.0;
        float sumW = 0.0;
        for (uint r = 0u; r < 32u; ++r) {
            float3 rayDir = gRayDirAndDist[r].xyz;
            float d = max(dot(octDir, rayDir), 0.0);
            if (d <= 0.0) continue;
            float w = pow(d, exponent);
            float s = gRayDirAndDist[r].w;
            sumS += w * s;
            sumS2 += w * (s * s);
            sumW += w;
        }

        float2 oldMom = hasHistory ? unpackHalf2(prevSlots[srcSlotIndex].distanceMoments[tid]) : float2(1.0, 1.0);
        float2 newMom = sumW > 1e-6 ? float2(sumS / sumW, sumS2 / sumW) : (hasHistory ? oldMom : float2(1.0, 1.0));
        float2 blendedMom = lerp(newMom, oldMom, hHist);
        if (!all(isfinite(blendedMom))) blendedMom = float2(1.0, 1.0);
        currSlots[globalSlot].distanceMoments[tid] = packHalf2(saturate(blendedMom));
    }

    GroupMemoryBarrierWithGroupSync();

    if (tid == 0u) {
        uint packedSkyVis = (1u << 30u)
                          | (gSkyVis6[0] << 0u)  | (gSkyVis6[1] << 5u)  | (gSkyVis6[2] << 10u)
                          | (gSkyVis6[3] << 15u) | (gSkyVis6[4] << 20u) | (gSkyVis6[5] << 25u);
        currSlots[globalSlot].posAndFlags = float4(probePos, asfloat(prevFlags | 2u));
        currSlots[globalSlot].state = uint4(params.frameState.x, params.frameState.y, asuint(1.0), packedSkyVis);
    }
}

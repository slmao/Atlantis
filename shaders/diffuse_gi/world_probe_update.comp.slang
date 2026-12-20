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

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 localId : SV_GroupThreadID) {
    WorldProbeParams params = paramsBuf[0];
    uint slotIndex = groupId.x;
    if (slotIndex >= params.gridDimsAndTotal.w) return;

    uint tid = localId.x;
    WorldProbeSlot prev = prevSlots[slotIndex];
    uint prevFlags = asuint(prev.posAndFlags.w);
    bool isActive = (prevFlags & 1u) != 0u;
    bool hasHistory = (prevFlags & 2u) != 0u && (prev.state.y == params.frameState.y);

    uint stride = max(params.frameState.z, 1u);
    bool shouldUpdate = isActive && ((slotIndex % stride) == (params.frameState.w % stride));

    if (!shouldUpdate) {
        // Preserve untouched slots across ping-pong swap.
        if (tid < 36u) currSlots[slotIndex].irradiance[tid] = prev.irradiance[tid];
        currSlots[slotIndex].distanceMoments[tid] = prev.distanceMoments[tid];
        if (tid == 0u) {
            currSlots[slotIndex].posAndFlags = prev.posAndFlags;
            currSlots[slotIndex].state = prev.state;
        }
        return;
    }

    float3 probePos = prev.posAndFlags.xyz;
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
                rad = (params.surfaceCacheInfo.y != 0u) ? max(skyEnvCube.SampleLevel(dir, 0.0).rgb, float3(0.0))
                                                        : float3(0.0);
                valid = 1.0;
                normDist = 1.0;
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
            } else {
                rad = float3(0.0);
                valid = 0.0;
                normDist = 1.0;
            }
#endif
        }
        gRayRadianceAndValid[tid] = float4(rad, valid);
        gRayDirAndDist[tid] = float4(dir, normDist);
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
        float4 oldVal = unpackHalf4(prev.irradiance[tid]);
        float3 blendedIrr = lerp(newIrr, oldVal.rgb, hHist);
        float blendedConf = lerp(coverage, oldVal.a, hHist);
        if (!all(isfinite(blendedIrr))) blendedIrr = float3(0.0);
        currSlots[slotIndex].irradiance[tid] = packHalf4(float4(max(blendedIrr, float3(0.0)), saturate(blendedConf)));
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

        float2 oldMom = unpackHalf2(prev.distanceMoments[tid]);
        float2 newMom = sumW > 1e-6 ? float2(sumS / sumW, sumS2 / sumW) : (hasHistory ? oldMom : float2(1.0, 1.0));
        float2 blendedMom = lerp(newMom, oldMom, hHist);
        if (!all(isfinite(blendedMom))) blendedMom = float2(1.0, 1.0);
        currSlots[slotIndex].distanceMoments[tid] = packHalf2(saturate(blendedMom));
    }

    if (tid == 0u) {
        currSlots[slotIndex].posAndFlags = float4(probePos, asfloat(prevFlags | 2u));
        currSlots[slotIndex].state = uint4(params.frameState.x, params.frameState.y, asuint(1.0), 0u);
    }
}

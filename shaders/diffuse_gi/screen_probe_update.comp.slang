#include "../deferred_opaque_probe/records.slang"
#include "roma_common.slang"
#include "roma_trace.slang"
#if !WORLD_PROBE_SURFACE_CACHE
#include "surface_radiance_cornell.slang"
#endif

[[vk::binding(0, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(1, 0)]] Sampler2D<float4> sceneShading;
[[vk::binding(2, 0)]] Sampler2D<float4> scenePayload;

#if WORLD_PROBE_SURFACE_CACHE
[[vk::binding(3, 0)]] SamplerCube skyEnvCube;
[[vk::binding(4, 0)]] StructuredBuffer<WorldProbeParams> worldParamsBuf;
[[vk::binding(5, 0)]] StructuredBuffer<ScreenProbeParams> screenParamsBuf;
[[vk::binding(6, 0)]] StructuredBuffer<RomaAxisGpu> axes;
[[vk::binding(7, 0)]] StructuredBuffer<uint> bomWords;
[[vk::binding(8, 0)]] StructuredBuffer<uint> romaWords;
[[vk::binding(9, 0)]] StructuredBuffer<uint> columnOffsets;
[[vk::binding(10, 0)]] StructuredBuffer<SurfaceVoxelStatic> surfaceStatic;
[[vk::binding(11, 0)]] StructuredBuffer<uint> surfaceLitRadiance;
[[vk::binding(12, 0)]] StructuredBuffer<ScreenProbeAnchor> prevAnchors;
[[vk::binding(13, 0)]] RWStructuredBuffer<ScreenProbeAnchor> currAnchors;
#else
[[vk::binding(3, 0)]] StructuredBuffer<WorldProbeParams> worldParamsBuf;
[[vk::binding(4, 0)]] StructuredBuffer<ScreenProbeParams> screenParamsBuf;
[[vk::binding(5, 0)]] StructuredBuffer<RomaAxisGpu> axes;
[[vk::binding(6, 0)]] StructuredBuffer<uint> romaWords;
[[vk::binding(7, 0)]] StructuredBuffer<CornellRectGpu> surfaceRects;
[[vk::binding(8, 0)]] StructuredBuffer<uint2> surfaceAtlas;
[[vk::binding(9, 0)]] StructuredBuffer<ScreenProbeAnchor> prevAnchors;
[[vk::binding(10, 0)]] RWStructuredBuffer<ScreenProbeAnchor> currAnchors;
#endif

groupshared float4 gAnchorPosAndDepth;
groupshared float4 gAnchorNormalAndClass;
groupshared uint gAnchorValidAndOffset;
groupshared float4 gRayRadAndWeight[16];
groupshared float gRayTotalWeight[16];

bool isValidScreenReceiver(float hwDepth, float materialClass, float metallic, float viewDepth) {
    bool standard = materialClass == 1.0 || materialClass == 2.0 || materialClass == 4.0;
    return hwDepth < 1.0 && standard && metallic <= 0.95 && isfinite(viewDepth) && viewDepth > 0.0 &&
           viewDepth <= 65000.0;
}

[shader("compute")]
[numthreads(16, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 localId : SV_GroupThreadID) {
    ScreenProbeParams sp = screenParamsBuf[0];
    uint tileX = groupId.x;
    uint tileY = groupId.y;
    if (tileX >= sp.screenAndTiles.z || tileY >= sp.screenAndTiles.w) return;
    uint tileIdx = tileY * sp.screenAndTiles.z + tileX;
    uint tid = localId.x;

    // 1. Thread 0 selects one real surface pixel closest to tile center (never averages depths).
    if (tid == 0u) {
        gAnchorPosAndDepth = float4(0.0);
        gAnchorNormalAndClass = float4(0.0);
        gAnchorValidAndOffset = 0u;

        static const int2 kOffsets[13] = {
            int2(8, 8),  int2(6, 8),  int2(10, 8), int2(8, 6),  int2(8, 10),
            int2(4, 4),  int2(12, 4), int2(4, 12), int2(12, 12),
            int2(2, 8),  int2(14, 8), int2(8, 2),  int2(8, 14),
        };
        int2 tileOrigin = int2(tileX * 16u, tileY * 16u);
        int2 extent = int2(sp.screenAndTiles.xy);

        for (int k = 0; k < 13; ++k) {
            int2 px = min(tileOrigin + kOffsets[k], extent - 1);
            int3 addr = int3(px, 0);
            float hwDepth = sceneDepth.Load(addr);
            if (hwDepth >= 1.0) continue;
            float depth = sp.projection.w / (hwDepth + sp.projection.z);
            float4 shading = sceneShading.Load(addr);
            float matClass = scenePayload.Load(addr).a;
            if (!isValidScreenReceiver(hwDepth, matClass, shading.w, depth)) continue;
            float3 worldN = decodeOctahedralNormal(shading.xy);
            if (!all(isfinite(worldN)) || dot(worldN, worldN) < 0.5) continue;

            float2 ndc = (float2(px) + 0.5) / float2(extent) * 2.0 - 1.0;
            float3 viewPos = float3((ndc + sp.projectionOffsetAndPad.xy) * sp.projection.xy, -1.0) * depth;
            float3 relWorld = mul(transpose((float3x3)sp.viewMatrix), viewPos);
            float3 worldPos = sp.camWorldPosAndBias.xyz + relWorld;

            uint localOff = uint(px.x - tileOrigin.x) | (uint(px.y - tileOrigin.y) << 4u);
            gAnchorPosAndDepth = float4(worldPos, depth);
            gAnchorNormalAndClass = float4(worldN, matClass);
            gAnchorValidAndOffset = 0x10000u | (localOff << 8u) | uint(matClass);
            break;
        }
    }

    GroupMemoryBarrierWithGroupSync();

    bool anchorValid = (gAnchorValidAndOffset & 0x10000u) != 0u;
    if (!anchorValid) {
        if (tid == 0u) {
            ScreenProbeAnchor emptyAnchor;
            emptyAnchor.worldPosAndDepth = float4(0.0);
            emptyAnchor.normalAndSurface = uint2(0u, 0u);
            emptyAnchor.irradianceAndConf = uint2(0u, 0u);
            emptyAnchor.lumMoments = uint2(0u, 0u);
            emptyAnchor.ageAndVersion = uint2(0u, sp.rayAndHistory.w);
            currAnchors[tileIdx] = emptyAnchor;
        }
        return;
    }

    // 2. All 16 threads trace outward-hemisphere ROMA rays (8 staggered checkerboard or 16 full).
    WorldProbeParams wp = worldParamsBuf[0];
    float3 anchorPos = gAnchorPosAndDepth.xyz;
    float3 anchorN = gAnchorNormalAndClass.xyz;
    float bias = sp.camWorldPosAndBias.w;
    float3 rayOrigin = anchorPos + anchorN * bias;

    uint rayCount = sp.rayAndHistory.x;
    uint frameIdx = sp.rayAndHistory.y;
    uint parity = (frameIdx + ((tileX ^ tileY) & 1u)) & 1u;
    uint gridI = tid >> 2u;
    uint gridJ = tid & 3u;
    bool activeRay = (rayCount >= 16u) || (((gridI + gridJ) & 1u) == parity);
    float invInclusion = (rayCount >= 16u) ? 1.0 : 2.0;

    float3 rad = float3(0.0);
    float weight = 0.0;
    float totalW = 0.0;

    if (activeRay) {
        RomaAxisGpu axis = axes[tid];
        int signDir = (dot(axis.wAndDw.xyz, anchorN) >= 0.0) ? 1 : -1;
        float3 dir = axis.wAndDw.xyz * float(signDir);
        float ndw = max(dot(anchorN, dir), 0.0);
        if (ndw > 0.0) {
            totalW = ndw * invInclusion;
            float constOverride = sp.temporalAndFilter.w;
            if (constOverride >= 0.0) {
                rad = float3(constOverride);
                weight = totalW;
            } else {
#if WORLD_PROBE_SURFACE_CACHE
                float3 halfExtents = wp.volumeHalfExtentsAndBeta.x > 0.0 ? wp.volumeHalfExtentsAndBeta.xyz
                                                                         : float3(axis.centerAndHalf.w);
                RomaTraceHit hit = (wp.surfaceCacheInfo.z != 0u)
                    ? traceBomDda(bomWords, axis.centerAndHalf.xyz, halfExtents, wp.romaInfo.x, wp.romaInfo.y,
                                  rayOrigin, dir)
                    : traceRomaAxis(romaWords, axis, tid, wp.romaInfo.x, wp.romaInfo.y, rayOrigin, signDir);
                if (hit.status == kTraceHit) {
                    float4 s = evaluateSurfaceCacheHit(wp, axis, hit, signDir, dir, bomWords, columnOffsets,
                                                       surfaceStatic, surfaceLitRadiance);
                    rad = s.rgb;
                    weight = totalW * saturate(s.a);
                } else if (hit.status == kTraceEscape) {
                    rad = (wp.surfaceCacheInfo.y != 0u) ? max(skyEnvCube.SampleLevel(dir, 0.0).rgb, float3(0.0))
                                                        : float3(0.0);
                    weight = totalW;
                } else {
                    rad = float3(0.0);
                    weight = 0.0;
                }
#else
                RomaTraceHit hit = traceRomaAxis(romaWords, axis, tid, wp.romaInfo.x, wp.romaInfo.y,
                                                 rayOrigin, signDir);
                if (hit.status == kTraceHit) {
                    SurfaceRadianceSample s = evaluateCornellHitRadiance(
                        wp, surfaceRects, surfaceAtlas, rayOrigin, dir, hit.tWorld);
                    rad = s.radiance;
                    weight = totalW * saturate(s.confidence);
                } else if (hit.status == kTraceEscape) {
                    rad = float3(0.0);
                    weight = totalW;
                } else {
                    rad = float3(0.0);
                    weight = 0.0;
                }
#endif
            }
        }
    }

    gRayRadAndWeight[tid] = float4(rad, weight);
    gRayTotalWeight[tid] = totalW;

    GroupMemoryBarrierWithGroupSync();

    // 3. Thread 0 reduces FP32 irradiance, reprojects & validates temporal history, and stores 48 B anchor.
    if (tid == 0u) {
        float3 sumRad = float3(0.0);
        float sumW = 0.0;
        float sumTotalW = 0.0;
        for (uint r = 0u; r < 16u; ++r) {
            sumRad += gRayRadAndWeight[r].rgb * gRayRadAndWeight[r].w;
            sumW += gRayRadAndWeight[r].w;
            sumTotalW += gRayTotalWeight[r];
        }

        float coverage = sumTotalW > 1e-6 ? saturate(sumW / sumTotalW) : 0.0;
        float3 currIrr = sumW > 1e-6 ? (kRomaPi * sumRad / sumW) : float3(0.0);
        if (!all(isfinite(currIrr))) {
            currIrr = float3(0.0);
            coverage = 0.0;
        }
        currIrr = max(currIrr, float3(0.0));

        float3 finalIrr = currIrr;
        float finalConf = coverage;
        uint finalAge = 1u;
        float currLum = dot(currIrr, float3(0.2126, 0.7152, 0.0722));
        float meanLum = currLum;
        float meanLumSq = currLum * currLum;

        bool allowHist = sp.rayAndHistory.z != 0u && sp.temporalAndFilter.x > 0.0 && sp.temporalAndFilter.w < 0.0;
        if (allowHist) {
            float4 prevClip = mul(sp.prevViewProj, float4(anchorPos, 1.0));
            if (all(isfinite(prevClip)) && prevClip.w > 1e-4 && prevClip.z >= 0.0 && prevClip.z <= prevClip.w) {
                float2 prevUv = (prevClip.xy / prevClip.w) * 0.5 + 0.5;
                if (all(prevUv >= 0.0) && all(prevUv <= 1.0)) {
                    float2 prevTileF = (prevUv * float2(sp.screenAndTiles.xy)) / 16.0 - 0.5;
                    int2 baseTile = int2(floor(prevTileF));
                    float2 frac = prevTileF - float2(baseTile);
                    int2 maxTile = int2(sp.screenAndTiles.zw) - 1;

                    float planeTol = max(sp.temporalAndFilter.y, 0.005 * gAnchorPosAndDepth.w);
                    float maxDisp = max(0.15, 0.04 * gAnchorPosAndDepth.w);
                    float normalCosMin = sp.temporalAndFilter.z;

                    float3 histIrrSum = float3(0.0);
                    float2 histLumSum = float2(0.0);
                    float histAgeSum = 0.0;
                    float histWeightSum = 0.0;

                    for (int dy = 0; dy <= 1; ++dy) {
                        for (int dx = 0; dx <= 1; ++dx) {
                            int2 pt = clamp(baseTile + int2(dx, dy), int2(0), maxTile);
                            uint prevIdx = uint(pt.y) * sp.screenAndTiles.z + uint(pt.x);
                            ScreenProbeAnchor prev = prevAnchors[prevIdx];
                            if ((prev.normalAndSurface.y & 0x10000u) == 0u) continue;
                            if (prev.ageAndVersion.y != sp.rayAndHistory.w) continue;
                            float3 prevN = unpackOctNormal16(prev.normalAndSurface.x);
                            if (dot(prevN, anchorN) < normalCosMin) continue;
                            float3 diff = anchorPos - prev.worldPosAndDepth.xyz;
                            if (abs(dot(diff, anchorN)) > planeTol) continue;
                            if (length(diff) > maxDisp) continue;

                            float bw = (dx == 0 ? (1.0 - frac.x) : frac.x) * (dy == 0 ? (1.0 - frac.y) : frac.y);
                            float4 prevIrr = unpackHalf4(prev.irradianceAndConf);
                            float w = max(bw, 1e-3) * saturate(prevIrr.a);
                            histIrrSum += prevIrr.rgb * w;
                            histLumSum += unpackHalf2(prev.lumMoments.x) * w;
                            histAgeSum += float(prev.ageAndVersion.x) * w;
                            histWeightSum += w;
                        }
                    }

                    if (histWeightSum > 1e-5) {
                        float3 histIrr = histIrrSum / histWeightSum;
                        float2 histLum = histLumSum / histWeightSum;
                        float prevAge = histAgeSum / histWeightSum;
                        float maxHistW = saturate(sp.temporalAndFilter.x);
                        float ageCap = prevAge / (prevAge + 1.0);
                        float hHist = min(maxHistW, ageCap);
                        finalIrr = lerp(currIrr, histIrr, hHist);
                        meanLum = lerp(currLum, histLum.x, hHist);
                        meanLumSq = lerp(currLum * currLum, histLum.y, hHist);
                        finalAge = min(uint(round(prevAge)) + 1u, 64u);
                        finalConf = max(coverage, 0.5);
                    }
                }
            }
        }

        ScreenProbeAnchor outAnchor;
        outAnchor.worldPosAndDepth = gAnchorPosAndDepth;
        outAnchor.normalAndSurface = uint2(packOctNormal16(anchorN), gAnchorValidAndOffset);
        outAnchor.irradianceAndConf = packHalf4(float4(max(finalIrr, float3(0.0)), saturate(finalConf)));
        outAnchor.lumMoments = uint2(packHalf2(float2(meanLum, meanLumSq)), asuint(coverage));
        outAnchor.ageAndVersion = uint2(finalAge, sp.rayAndHistory.w);
        currAnchors[tileIdx] = outAnchor;
    }
}

// Spec 0290 / ADR 0326: Budgeted world-seeded Surfel lighting (16-ray ROMA-2Z + Wave 7B cosine BOM-DDA + Wave 9A Far).
#include "surfel_common.slang"
#include "roma_trace.slang"

[[vk::binding(0, 0)]] SamplerCube skyEnvCube;
[[vk::binding(1, 0)]] StructuredBuffer<WorldProbeParams> worldParamsBuf;
[[vk::binding(2, 0)]] StructuredBuffer<SurfelParams> surfelParamsBuf;
[[vk::binding(3, 0)]] StructuredBuffer<RomaAxisGpu> axes;
[[vk::binding(4, 0)]] StructuredBuffer<uint> bomWords;
[[vk::binding(5, 0)]] StructuredBuffer<uint> romaWords;
[[vk::binding(6, 0)]] StructuredBuffer<uint> columnOffsets;
[[vk::binding(7, 0)]] StructuredBuffer<SurfaceVoxelStatic> surfaceStatic;
[[vk::binding(8, 0)]] StructuredBuffer<uint> surfaceLitRadiance;
[[vk::binding(9, 0)]] StructuredBuffer<WorldProbeSlot> prevWorldSlots;
[[vk::binding(10, 0)]] RWStructuredBuffer<uint> surfelMeta;
[[vk::binding(11, 0)]] RWStructuredBuffer<SurfelGpu> surfelPool;
[[vk::binding(12, 0)]] RWStructuredBuffer<uint2> surfelRawIrr;

groupshared uint gSurfelId;
groupshared SurfelGpu gSurfel;
groupshared float4 gRayRadAndWeight[16];
groupshared float gRayTotalWeight[16];
groupshared float4 gRayBentAndVis[16];     // xyz = dir * w * vis, w = w * vis (Spec 0342 / ADR 0376 D1)
groupshared float4 gRomaIrrAndSuppFlag;    // rgb = ROMA currIrr, w = 1 if run world-seeded cosine BOM-DDA
groupshared float4 gRomaBentAndAo;         // xyz = ROMA bentN, w = ROMA bentAo
groupshared uint gLightMeta;               // [0..2]=prevSticky, [8..14]=effRaw, b16=highVar, b17=prevKeep, b18=canRunSupp, b19=reset, b20=romaValid, b21=unsafeOrigin

// World-space stable R2 stratified 4x4 cosine hemisphere sampler keyed by (surfelId, frameIdx).
float3 sampleSurfelCosineDir(float3 n, uint stratumIdx, uint surfelId, uint frameIdx) {
    float3 up = abs(n.y) < 0.999 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 t = normalize(cross(up, n));
    float3 b = cross(n, t);

    uint h = (surfelId * 747796405u + 2891336453u);
    h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
    h = (h >> 22u) ^ h;
    float2 baseJitter = float2(float(h & 0xFFFFu), float((h >> 16u) & 0xFFFFu)) * (1.0 / 65536.0);
    float2 jitter = frac(baseJitter + float(frameIdx) * float2(0.7548776662, 0.5698402909));

    float2 u = (float2(float(stratumIdx & 3u), float(stratumIdx >> 2u)) + jitter) * 0.25;
    float r = sqrt(saturate(u.x));
    float phi = (2.0 * kRomaPi) * u.y;
    float3 localD = float3(r * cos(phi), r * sin(phi), sqrt(max(1.0 - u.x, 0.0)));
    return normalize(t * localD.x + b * localD.y + n * localD.z);
}

[shader("compute")]
[numthreads(16, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 localId : SV_GroupThreadID) {
    SurfelParams sp = surfelParamsBuf[0];
    uint tid = localId.x;

    uint maxUpdates = min(sp.poolAndBudget.z, kSurfelMaxUpdates);
    uint priorityBudget = min(sp.poolAndBudget.w, maxUpdates);
    uint spawnBudget = priorityBudget / 2u;
    uint maintPrioBudget = priorityBudget - spawnBudget;
    uint rotateBudget = maxUpdates - priorityBudget;

    // Group 0 Thread 0 commits surfel_spawn's monotonic free-list allocations for next frame's maintain pass.
    if (groupId.x == 0u && tid == 0u) {
        uint snap = surfelMeta[kMetaFreeSnapshot];
        uint used = min(surfelMeta[kMetaAllocCursor], min(snap, spawnBudget));
        surfelMeta[kMetaFreeTop] = snap - used;
    }

    if (groupId.x >= maxUpdates) return;

    if (tid == 0u) {
        gSurfelId = 0xFFFFFFFFu;
        bool activeSlot = false;
        if (groupId.x < spawnBudget) {
            uint snap = surfelMeta[kMetaFreeSnapshot];
            uint spawned = min(surfelMeta[kMetaAllocCursor], min(snap, spawnBudget));
            activeSlot = groupId.x < spawned;
        } else if (groupId.x < priorityBudget) {
            uint pIdx = groupId.x - spawnBudget;
            uint pCount = min(surfelMeta[kMetaUpdatePriorityCount], maintPrioBudget);
            activeSlot = pIdx < pCount;
        } else {
            uint rIdx = groupId.x - priorityBudget;
            uint rCount = min(surfelMeta[kMetaUpdateRotateCount], rotateBudget);
            activeSlot = rIdx < rCount;
        }
        if (activeSlot) {
            uint sid = surfelMeta[kMetaUpdateQueueBase + groupId.x];
            if (sid < min(sp.poolAndBudget.x, kSurfelMaxCount)) {
                SurfelGpu s = surfelPool[sid];
                if (s.posAndRadius.w > 0.0 && (s.geomAndState.y & kSurfelFlagActive) != 0u) {
                    gSurfelId = sid;
                    gSurfel = s;
                }
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();
    if (gSurfelId == 0xFFFFFFFFu) return;

    WorldProbeParams wp = worldParamsBuf[0];
    uint frameIdx = sp.frameAndFlags.x;
    float constOverride = sp.projectionOffsetScale.w;
    float3 anchorN = unpackOctNormal16(gSurfel.geomAndState.x);
    float3 rayOrigin = gSurfel.originAndPad.xyz;
    float3 halfExtents = wp.volumeHalfExtentsAndBeta.x > 0.0 ? wp.volumeHalfExtentsAndBeta.xyz
                                                             : float3(wp.volumeCenterAndHalf.w);

    // 1. Primary 16-ray outward-hemisphere ROMA-2Z + Wave 9A Near->Far continuation.
    RomaAxisGpu axis = axes[tid];
    int signDir = (dot(axis.wAndDw.xyz, anchorN) >= 0.0) ? 1 : -1;
    float3 dir = axis.wAndDw.xyz * float(signDir);
    float ndw = max(dot(anchorN, dir), 0.0);

    float3 rad = float3(0.0);
    float weight = 0.0;
    float totalW = ndw;
    float contactR = clamp(3.5 * gSurfel.posAndRadius.w, 0.35, 1.50);
    float localVis = 1.0;
    if (ndw > 0.0) {
        if (constOverride >= 0.0) {
            rad = float3(constOverride);
            weight = totalW;
        } else {
            RomaTraceHit hit = (wp.surfaceCacheInfo.z != 0u)
                ? traceBomDda(bomWords, axis.centerAndHalf.xyz, halfExtents, wp.romaInfo.x, wp.romaInfo.y,
                              rayOrigin, dir)
                : traceRomaAxis(romaWords, axis, tid, wp.romaInfo.x, wp.romaInfo.y, rayOrigin, signDir);
            if (hit.status == kTraceHit) {
                float4 s = evaluateSurfaceCacheHit(wp, axis, hit, signDir, dir, bomWords, columnOffsets,
                                                   surfaceStatic, surfaceLitRadiance);
                rad = s.rgb;
                weight = totalW * saturate(s.a);
                localVis = smoothstep(0.08 * contactR, contactR, hit.tWorld);
            } else if (hit.status == kTraceEscape) {
                float3 skyRad = (wp.surfaceCacheInfo.y != 0u) ? max(skyEnvCube.SampleLevel(dir, 0.0).rgb, float3(0.0))
                                                              : float3(0.0);
                rad = ((wp.surfaceCacheInfo.w & 4u) != 0u)
                          ? evaluateNearToFarContinuationFast(prevWorldSlots, worldParamsBuf[1], wp.gridDimsAndTotal.w,
                                                              rayOrigin, dir, axis.centerAndHalf.xyz, halfExtents, skyRad)
                          : skyRad;
                weight = totalW;
            }
        }
    }

    gRayRadAndWeight[tid] = float4(rad, weight);
    gRayTotalWeight[tid] = totalW;
    gRayBentAndVis[tid] = (ndw > 0.0) ? float4(dir * (ndw * localVis), ndw * localVis) : float4(0.0);
    GroupMemoryBarrierWithGroupSync();

    // 2. Thread 0 reduces ROMA estimate and decides workgroup-uniform world-seeded cosine BOM-DDA supplement.
    float romaCoverage = 0.0;
    float maxRayShare = 0.0;
    if (tid == 0u) {
        float lums[16];
        uint nValid = 0u;
        float sumLum = 0.0;
        if (constOverride < 0.0) {
            for (uint r = 0u; r < 16u; ++r) {
                if (gRayRadAndWeight[r].w > 1e-6) {
                    float l = dot(gRayRadAndWeight[r].rgb, float3(0.2126, 0.7152, 0.0722));
                    sumLum += l;
                    uint j = nValid;
                    while (j > 0u && lums[j - 1u] > l) {
                        lums[j] = lums[j - 1u];
                        --j;
                    }
                    lums[j] = l;
                    ++nValid;
                }
            }
        }
        float q75Lum = (nValid >= 4u) ? lums[(nValid * 3u) / 4u - 1u] : 0.0;
        float maxRayLum = (nValid >= 1u) ? lums[nValid - 1u] : 0.0;
        float rayKnee = (nValid >= 4u) ? max(q75Lum * 3.5, 0.75) : 1e30;
        maxRayShare = (sumLum > 1e-5) ? saturate(maxRayLum / sumLum) : 0.0;

        float3 sumRad = float3(0.0);
        float sumW = 0.0;
        float sumTotalW = 0.0;
        float3 romaBentSum = float3(0.0);
        float romaVisSum = 0.0;
        for (uint r = 0u; r < 16u; ++r) {
            float3 rRad = gRayRadAndWeight[r].rgb;
            float rW = gRayRadAndWeight[r].w;
            if (rW > 1e-6 && rayKnee < 1e20) {
                float rLum = dot(rRad, float3(0.2126, 0.7152, 0.0722));
                if (rLum > rayKnee) {
                    float excess = rLum - rayKnee;
                    float compLum = rayKnee + excess / (1.0 + excess / max(rayKnee, 1e-3));
                    rRad *= (compLum / rLum);
                }
            }
            sumRad += rRad * rW;
            sumW += rW;
            sumTotalW += gRayTotalWeight[r];
            romaBentSum += gRayBentAndVis[r].xyz;
            romaVisSum += gRayBentAndVis[r].w;
        }

        float3 romaIrr = (sumW > 1e-6) ? (kRomaPi * sumRad / sumW) : float3(0.0);
        if (!all(isfinite(romaIrr))) romaIrr = float3(0.0);
        romaIrr = max(romaIrr, float3(0.0));
        romaCoverage = (sumTotalW > 1e-6) ? saturate(sumW / sumTotalW) : 0.0;
        float romaBentAo = (constOverride >= 0.0) ? 1.0 : ((sumTotalW > 1e-6) ? saturate(romaVisSum / sumTotalW) : 1.0);
        float romaBentLen2 = dot(romaBentSum, romaBentSum);
        float3 romaBentN = (constOverride >= 0.0 || romaBentLen2 <= 1e-8) ? anchorN : (romaBentSum * rsqrt(romaBentLen2));
        if (dot(romaBentN, anchorN) < 0.05) romaBentN = normalize(lerp(anchorN, romaBentN, 0.5));
        gRomaBentAndAo = float4(romaBentN, romaBentAo);

        uint state = gSurfel.geomAndState.y;
        float safeOriginConf = unpackSurfelSafeOriginConf(gSurfel.irradianceAndStats.w);
        bool unsafeOrigin = (constOverride < 0.0) && (safeOriginConf <= 0.01);
        bool hasPrev = (state & kSurfelFlagHasValidIrr) != 0u;
        bool litVersionChanged = (asuint(gSurfel.originAndPad.w) != sp.frameAndFlags.y);
        bool resetHistory = (!hasPrev) || litVersionChanged || (constOverride >= 0.0);
        // Mask stale age/sticky/keepProbing on reset before making the scheduling decision.
        uint effRaw = resetHistory ? 0u : decodeSurfelSampleRaw(state);
        uint prevSticky = resetHistory ? 0u : ((state >> 5u) & 7u);
        bool prevKeep = resetHistory ? false : ((state & kSurfelFlagCosineMode) != 0u);
        bool enableCosine = (sp.frameAndFlags.w & 4u) != 0u;
        bool canRunSupp = enableCosine && (wp.surfaceCacheInfo.z == 0u) && (constOverride < 0.0) && !unsafeOrigin;
        bool highVar = (nValid >= 4u) && (maxRayLum > max(q75Lum * 2.5, 0.75));
        bool periodicProbe = (effRaw & 3u) == 0u;
        bool runSupp = canRunSupp && (highVar || (prevSticky > 0u) || prevKeep || periodicProbe);
        bool romaValid = (constOverride >= 0.0) || (sumW > 1e-6);

        gRomaIrrAndSuppFlag = float4(romaIrr, runSupp ? 1.0 : 0.0);
        gLightMeta = prevSticky | (effRaw << 8u) | (highVar ? (1u << 16u) : 0u) |
                     (prevKeep ? (1u << 17u) : 0u) | (canRunSupp ? (1u << 18u) : 0u) |
                     (resetHistory ? (1u << 19u) : 0u) | (romaValid ? (1u << 20u) : 0u) |
                     (unsafeOrigin ? (1u << 21u) : 0u);
    }
    GroupMemoryBarrierWithGroupSync();

    // 3. Workgroup-uniform 16-ray bounded stratified cosine BOM-DDA (world-space seed).
    if (gRomaIrrAndSuppFlag.w > 0.5) {
        float3 cDir = sampleSurfelCosineDir(anchorN, tid, gSurfelId, frameIdx);
        RomaTraceHit hit = traceBomDdaBounded(bomWords, wp.volumeCenterAndHalf.xyz, halfExtents,
                                              wp.romaInfo.x, wp.romaInfo.y, rayOrigin, cDir, 64u);
        float3 sRad = float3(0.0);
        float sW = 0.0;
        float obsW = 0.0;
        float cVis = 1.0;
        if (hit.status == kTraceHit) {
            float4 s = lookupSurfaceCacheVoxel(bomWords, columnOffsets, surfaceStatic, surfaceLitRadiance,
                                               hit.cell, wp.romaInfo.x, wp.romaInfo.y, wp.surfaceCacheInfo.x, cDir);
            if (all(isfinite(s.rgb)) && isfinite(s.a) && s.a > 1e-6) {
                sRad = max(s.rgb, float3(0.0));
                sW = saturate(s.a);
                obsW = sW;
                cVis = smoothstep(0.08 * contactR, contactR, hit.tWorld);
            }
        } else if (hit.status == kTraceEscape) {
            float3 skyRad = (wp.surfaceCacheInfo.y != 0u) ? max(skyEnvCube.SampleLevel(cDir, 0.0).rgb, float3(0.0))
                                                          : float3(0.0);
            float3 escRad = ((wp.surfaceCacheInfo.w & 4u) != 0u)
                                ? evaluateNearToFarContinuationFast(prevWorldSlots, worldParamsBuf[1], wp.gridDimsAndTotal.w,
                                                                    rayOrigin, cDir, wp.volumeCenterAndHalf.xyz, halfExtents, skyRad)
                                : skyRad;
            if (all(isfinite(escRad))) {
                sRad = max(escRad, float3(0.0));
                sW = 1.0;
                obsW = 1.0;
            }
        } else if (hit.status == kTraceMaxSteps) {
            // Retain ROMA energy backfill for partial-unknown mixes without counting as independent support or open AO.
            sRad = gRomaIrrAndSuppFlag.rgb / kRomaPi;
            sW = 1.0;
            obsW = 0.0;
        }
        gRayRadAndWeight[tid] = float4(sRad, sW);
        gRayTotalWeight[tid] = obsW;
        gRayBentAndVis[tid] = (obsW > 1e-6) ? float4(cDir * (cVis * obsW), cVis * obsW) : float4(0.0);
    }
    GroupMemoryBarrierWithGroupSync();

    // 4. Thread 0 separates actual estimator from persistent probing intent and writes updated SurfelGpu.
    if (tid == 0u) {
        uint state = gSurfel.geomAndState.y;
        uint prevBentPacked = gSurfel.irradianceAndStats.w;
        float safeOriginConf = unpackSurfelSafeOriginConf(prevBentPacked);
        uint prevSticky = gLightMeta & 7u;
        uint effRaw = (gLightMeta >> 8u) & kSurfelSampleMask;
        bool highVar = (gLightMeta & (1u << 16u)) != 0u;
        bool prevKeep = (gLightMeta & (1u << 17u)) != 0u;
        bool canRunSupp = (gLightMeta & (1u << 18u)) != 0u;
        bool resetHistory = (gLightMeta & (1u << 19u)) != 0u;
        bool romaValid = (gLightMeta & (1u << 20u)) != 0u;
        bool unsafeOrigin = (gLightMeta & (1u << 21u)) != 0u;

        // Preserve prior valid history (or defer brand-new surfel to WorldProbe) when origin is buried in lagging BOM.
        if (unsafeOrigin) {
            gSurfel.geomAndState.y = (state & ~kSurfelFlagDirty);
            gSurfel.geomAndState.w = frameIdx;
            surfelPool[gSurfelId] = gSurfel;
            return;
        }

        float3 currIrr = gRomaIrrAndSuppFlag.rgb;
        float coverage = romaCoverage;
        float3 currBentN = gRomaBentAndAo.xyz;
        float currBentAo = gRomaBentAndAo.w;
        bool usedDda = false;
        bool validMismatch = false;
        bool hasValidCandidate = romaValid;

        if (gRomaIrrAndSuppFlag.w > 0.5) {
            float ddaLums[16];
            uint dValid = 0u;
            float dSumLum = 0.0;
            float ddaIndepW = 0.0;
            for (uint r = 0u; r < 16u; ++r) {
                float obsW = gRayTotalWeight[r];
                if (obsW > 1e-6) {
                    ddaIndepW += obsW;
                    float l = dot(gRayRadAndWeight[r].rgb, float3(0.2126, 0.7152, 0.0722));
                    dSumLum += l;
                    uint j = dValid;
                    while (j > 0u && ddaLums[j - 1u] > l) {
                        ddaLums[j] = ddaLums[j - 1u];
                        --j;
                    }
                    ddaLums[j] = l;
                    ++dValid;
                }
            }
            if (ddaIndepW > 1e-6) {
                float ddaKnee = (dValid >= 4u) ? max(ddaLums[(dValid * 3u) / 4u - 1u] * 5.0, 1.6) : 1e30;
                if (dValid >= 1u && dSumLum > 1e-5) maxRayShare = saturate(ddaLums[dValid - 1u] / dSumLum);

                float3 ddaSumRad = float3(0.0);
                float ddaSumW = 0.0;
                float3 ddaBentSum = float3(0.0);
                float ddaVisSum = 0.0;
                for (uint r = 0u; r < 16u; ++r) {
                    float3 rRad = gRayRadAndWeight[r].rgb;
                    float rW = gRayRadAndWeight[r].w;
                    if (gRayTotalWeight[r] > 1e-6 && ddaKnee < 1e20) {
                        float rLum = dot(rRad, float3(0.2126, 0.7152, 0.0722));
                        if (rLum > ddaKnee) {
                            float excess = rLum - ddaKnee;
                            float compLum = ddaKnee + excess / (1.0 + excess / max(ddaKnee, 1e-3));
                            rRad *= (compLum / rLum);
                        }
                    }
                    ddaSumRad += rRad * rW;
                    ddaSumW += rW;
                    ddaBentSum += gRayBentAndVis[r].xyz;
                    ddaVisSum += gRayBentAndVis[r].w;
                }
                if (ddaSumW > 1e-6) {
                    float3 ddaIrr = kRomaPi * ddaSumRad / ddaSumW;
                    if (all(isfinite(ddaIrr))) {
                        ddaIrr = max(ddaIrr, float3(0.0));
                        usedDda = true;
                        hasValidCandidate = true;
                        currIrr = ddaIrr;
                        float indepFrac = saturate(ddaIndepW * (1.0 / 16.0));
                        coverage = indepFrac;

                        // Normalize Bent/AO strictly over independent observations and blend smoothly with ROMA on partial unknown.
                        float ddaAo = saturate(ddaVisSum / ddaIndepW);
                        float ddaBentLen2 = dot(ddaBentSum, ddaBentSum);
                        float3 ddaBentN = (ddaBentLen2 > 1e-8) ? (ddaBentSum * rsqrt(ddaBentLen2)) : anchorN;
                        if (dot(ddaBentN, anchorN) < 0.05) ddaBentN = normalize(lerp(anchorN, ddaBentN, 0.5));
                        currBentAo = lerp(gRomaBentAndAo.w, ddaAo, indepFrac);
                        float3 mixBent = lerp(gRomaBentAndAo.xyz * max(gRomaBentAndAo.w, 0.05),
                                              ddaBentN * max(ddaAo, 0.05), indepFrac);
                        float mixLen2 = dot(mixBent, mixBent);
                        currBentN = (isfinite(mixLen2) && mixLen2 > 1e-8) ? (mixBent * rsqrt(mixLen2)) : anchorN;

                        if (romaValid) {
                            float romaLum = dot(gRomaIrrAndSuppFlag.rgb, float3(0.2126, 0.7152, 0.0722));
                            float ddaLum = dot(ddaIrr, float3(0.2126, 0.7152, 0.0722));
                            float3 diffRgb = abs(ddaIrr - gRomaIrrAndSuppFlag.rgb);
                            float maxDiffC = max(diffRgb.r, max(diffRgb.g, diffRgb.b));
                            float romaRef = max(romaLum, max(gRomaIrrAndSuppFlag.r,
                                                             max(gRomaIrrAndSuppFlag.g, gRomaIrrAndSuppFlag.b)));
                            validMismatch = (abs(ddaLum - romaLum) > max(0.25 * romaLum, 0.015)) ||
                                            (maxDiffC > max(0.30 * romaRef, 0.02));
                        }
                    }
                }
            }
        }

        // Do not advance phase, sticky, keepProbing, or history moments when neither estimator produced a valid result.
        if (!hasValidCandidate) {
            gSurfel.geomAndState.y = (state & ~kSurfelFlagDirty);
            gSurfel.geomAndState.w = frameIdx;
            surfelPool[gSurfelId] = gSurfel;
            return;
        }

        bool dirty = (state & kSurfelFlagDirty) != 0u;
        bool isDynamicBody = ((state >> 24u) & 0xFFu) != 0u;
        bool nearDynamic = (state & kSurfelFlagNearDynamic) != 0u;
        bool rearm = canRunSupp && (highVar || validMismatch);
        uint stickyCooldown = !canRunSupp ? 0u : (rearm ? 7u : (prevSticky > 0u ? (prevSticky - 1u) : 0u));
        bool keepProbing = (stickyCooldown > 0u);
        bool modeChanged = (!resetHistory) && (keepProbing != prevKeep);

        uint prevAge = min(effRaw, kSurfelSampleMaxAge);
        uint newRaw = advanceSurfelSampleRaw(effRaw, resetHistory);
        uint newAge = min(newRaw, kSurfelSampleMaxAge);

        float currLum = dot(currIrr, float3(0.2126, 0.7152, 0.0722));
        float3 finalIrr = currIrr;
        float meanLum = currLum;
        float meanLumSq = currLum * currLum;
        float3 finalBentN = (constOverride >= 0.0) ? anchorN : currBentN;
        float finalBentAo = (constOverride >= 0.0) ? 1.0 : currBentAo;

        if (!resetHistory) {
            float4 prevIrrRel = unpackHalf4(surfelRawIrr[gSurfelId]);
            float2 prevLum = unpackHalf2(gSurfel.irradianceAndStats.z);

            // Temporal filter tracks actual committed estimator (usedDda), while modeChanged reflects persistent probing intent.
            bool dynamicLight = (sp.frameAndFlags.w & 8u) != 0u;
            float relJump = abs(currLum - prevLum.x) / max(max(currLum, prevLum.x), 0.15);
            bool romaJump = (!usedDda) && (relJump > 0.65);
            float minAlpha =
                dirty ? 0.45
                      : (dynamicLight ? ((relJump > 0.65) ? 0.45 : 0.25)
                                      : ((isDynamicBody || nearDynamic)
                                             ? (usedDda ? (nearDynamic ? 0.22 : 0.14) : 0.25)
                                             : (romaJump ? 0.35
                                                         : (modeChanged ? 0.22 : (usedDda ? 0.032 : 0.10)))));
            float alpha = max(1.0 / float(newAge), minAlpha);

            if (usedDda && !dynamicLight && !dirty && prevAge >= 4u && currLum > 1e-5) {
                float sigma = sqrt(max(prevLum.y - prevLum.x * prevLum.x, 0.0));
                float maxCurrLum = max(prevLum.x + 2.5 * sigma + 0.10, prevLum.x * 2.1 + 0.16);
                if (currLum > maxCurrLum) {
                    currIrr *= (maxCurrLum / currLum);
                    currLum = maxCurrLum;
                } else if (!nearDynamic && prevAge >= 6u && prevLum.x > 0.02) {
                    float minCurrLum = max(prevLum.x - 2.5 * sigma - 0.04, prevLum.x * 0.45);
                    if (currLum < minCurrLum) {
                        float3 clamped = (currLum > 1e-5) ? (currIrr * (minCurrLum / currLum))
                                                          : (prevIrrRel.rgb * (minCurrLum / max(prevLum.x, 1e-5)));
                        currIrr = clamped;
                        currLum = minCurrLum;
                    }
                }
            }
            finalIrr = lerp(prevIrrRel.rgb, currIrr, alpha);
            meanLum = lerp(prevLum.x, currLum, alpha);
            meanLumSq = lerp(prevLum.y, currLum * currLum, alpha);
            float prevBentAo = unpackSurfelBentAo(prevBentPacked);
            float3 prevBentN = unpackSurfelBentNormal(prevBentPacked);
            finalBentAo = lerp(prevBentAo, currBentAo, alpha);
            float3 blendedBent = lerp(prevBentN * max(prevBentAo, 0.05), currBentN * max(currBentAo, 0.05), alpha);
            float bLen2 = dot(blendedBent, blendedBent);
            finalBentN = (isfinite(bLen2) && bLen2 > 1e-8) ? (blendedBent * rsqrt(bLen2)) : anchorN;
        }

        float sampleRamp = saturate(float(newAge) * 0.35 + 0.30);
        float reliability = saturate(coverage * safeOriginConf * sampleRamp);
        if (constOverride >= 0.0) reliability = 1.0;

        uint newState = (state & (kSurfelFlagActive | kSurfelFlagVisible | kSurfelFlagNearDynamic | 0xFFFF0000u)) |
                        kSurfelFlagHasValidIrr |
                        (keepProbing ? kSurfelFlagCosineMode : 0u) |
                        ((stickyCooldown & 7u) << 5u);
        newState = packSurfelSampleRaw(newState, newRaw);

        uint2 packedIrr = packHalf4(float4(max(finalIrr, float3(0.0)), reliability));
        gSurfel.geomAndState.y = newState;
        gSurfel.geomAndState.w = frameIdx;
        gSurfel.irradianceAndStats = uint4(
            packedIrr,
            packHalf2(float2(meanLum, meanLumSq)),
            packSurfelBentAndConf(finalBentN, finalBentAo, safeOriginConf));
        gSurfel.originAndPad.w = asfloat((constOverride >= 0.0) ? 0xFFFFFFFFu : sp.frameAndFlags.y);
        surfelRawIrr[gSurfelId] = packedIrr;
        surfelPool[gSurfelId] = gSurfel;
    }
}

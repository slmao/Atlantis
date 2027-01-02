// Spec 0290 / ADR 0326: Surfel lifecycle maintenance, dynamic BOM recycling, tile counting & update queueing.
#include "surfel_common.slang"
#include "roma_trace.slang"

[[vk::binding(0, 0)]] StructuredBuffer<WorldProbeParams> worldParamsBuf;
[[vk::binding(1, 0)]] StructuredBuffer<SurfelParams> surfelParamsBuf;
[[vk::binding(2, 0)]] StructuredBuffer<uint> bomWords;
[[vk::binding(3, 0)]] RWStructuredBuffer<SurfelGpu> surfelPool;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> surfelMeta;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> surfelTileScratch;
[[vk::binding(6, 0)]] StructuredBuffer<SurfelDynamicBodyGpu> dynamicBodies;
[[vk::binding(7, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(8, 0)]] Sampler2D<float2> motionVectors;

float surfelLinearViewDepth(SurfelParams sp, float hwDepth) {
    return sp.projection.w / (hwDepth + sp.projection.z);
}

float4 computeMaintainSafeOrigin(WorldProbeParams wp, float3 anchorPos, float3 geoN, float maxBias,
                                 bool isDynamicBody) {
    uint n = max(wp.romaInfo.x, 1u);
    uint wpc = max(wp.romaInfo.y, 1u);
    float3 center = wp.volumeCenterAndHalf.xyz;
    float3 halfExtents = wp.volumeHalfExtentsAndBeta.x > 0.0 ? wp.volumeHalfExtentsAndBeta.xyz
                                                             : float3(wp.volumeCenterAndHalf.w);
    float3 cellSize = (2.0 * halfExtents) / float(n);
    float h = max(dot(abs(geoN), cellSize), 1e-3);
    float cap = max(maxBias, 0.5 * h);
    float offs[4] = {min(0.35 * h, cap), min(0.70 * h, cap), min(1.05 * h, cap), min(1.45 * h, cap)};
    bool occ[4];
    int3 tmpVoxel;
    [unroll]
    for (int i = 0; i < 4; ++i) {
        occ[i] = bomPointToVoxel(bomWords, anchorPos + geoN * offs[i], center, halfExtents, n, wpc, tmpVoxel);
    }
    float chosen = min(0.5 * h, cap);
    float conf = 0.0;  // Spec 0382 / ADR 0410: buried static origins report unsafeOrigin instead of self-hitting.
    if (!isDynamicBody) {
        if (!occ[1] && !occ[2]) { chosen = offs[2]; conf = 1.0; }
        else if (!occ[1]) { chosen = offs[1]; conf = 0.9; }
        else if (!occ[0]) { chosen = offs[0]; conf = 0.85; }
        else if (!occ[2]) { chosen = offs[2]; conf = 1.0; }
        else if (!occ[3]) { chosen = offs[3]; conf = 1.0; }
    } else {
        // Hollow-shell-safe lagging-BOM step: check occ[1..3] before accepting offs[2] so a lagging outer shell
        // at offs[3] (1.45h) never traps safeOrigin inside the hollow crate interior.
        float e1 = 2.0 * h;
        float e2 = 2.75 * h;
        bool occE1 = bomPointToVoxel(bomWords, anchorPos + geoN * e1, center, halfExtents, n, wpc, tmpVoxel);
        bool occE2 = bomPointToVoxel(bomWords, anchorPos + geoN * e2, center, halfExtents, n, wpc, tmpVoxel);
        if (!occ[1] && !occ[2] && !occ[3]) { chosen = offs[2]; conf = 1.0; }
        else if (occ[1] && !occ[2] && !occ[3]) { chosen = offs[2]; conf = 0.95; }
        else if (occ[2] && !occ[3] && !occE1) { chosen = offs[3]; conf = 0.95; }
        else if (occ[3] && !occE1 && !occE2) { chosen = e1; conf = 0.90; }
        else { chosen = offs[2]; conf = 0.0; }
    }
    return float4(anchorPos + geoN * chosen, conf);
}

groupshared uint gRotateTaken;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint3 localId : SV_GroupThreadID) {
    // Spec 0386 R1 / ADR 0413: workgroup-uniform quota init before any early return prevents partial-group starvation.
    if (localId.x == 0u) gRotateTaken = 0u;
    GroupMemoryBarrierWithGroupSync();

    SurfelParams sp = surfelParamsBuf[0];
    uint rawIdx = tid.x;
    uint maxSurfels = min(sp.poolAndBudget.x, kSurfelMaxCount);
    if (rawIdx >= maxSurfels) return;

    uint flags = sp.frameAndFlags.w;
    bool resetPool = (flags & 1u) != 0u;
    uint sceneGenLow8 = (flags >> 8u) & 0xFFu;
    uint frameIdx = sp.frameAndFlags.x;
    uint nearRev = sp.frameAndFlags.z;

    if (resetPool) {
        SurfelGpu emptyS;
        emptyS.posAndRadius = float4(0.0);
        emptyS.geomAndState = uint4(0u);
        emptyS.irradianceAndStats = uint4(0u);
        emptyS.originAndPad = float4(0.0);
        surfelPool[rawIdx] = emptyS;
        surfelMeta[kMetaFreeStackBase + rawIdx] = maxSurfels - 1u - rawIdx;
        if (rawIdx == 0u) {
            surfelMeta[kMetaFreeTop] = maxSurfels;
            surfelMeta[kMetaFreeSnapshot] = maxSurfels;
            surfelMeta[kMetaLastNearRev] = nearRev;
            surfelMeta[kMetaLastSceneGen] = sceneGenLow8;
        }
        return;
    }

    // Workgroup-coalesced Van der Corput bit-reversal XOR bijection over 64-surfel blocks:
    // spreads any active prefix uniformly across GPU dispatch order and rotates first-in-line round-robin.
    uint id = rawIdx;
    if (maxSurfels == kSurfelMaxCount) {
        uint permGroup = (reversebits(rawIdx >> 6u) >> 23u) ^ (frameIdx & 511u);
        uint permLane = ((rawIdx & 63u) + frameIdx * 17u + ((frameIdx >> 2u) << 4u)) & 63u;
        id = (permGroup << 6u) | permLane;
    } else if (maxSurfels > 0u) {
        id = (rawIdx + frameIdx * 4099u) % maxSurfels;
    }

    bool bomRevChanged = (surfelMeta[kMetaLastNearRev] != nearRev);

    SurfelGpu s = surfelPool[id];
    uint state = s.geomAndState.y;
    if (s.posAndRadius.w <= 0.0 || (state & kSurfelFlagActive) == 0u) return;

    WorldProbeParams wp = worldParamsBuf[0];
    float3 nearCenter = wp.volumeCenterAndHalf.xyz;
    float3 nearHalf = (wp.volumeHalfExtentsAndBeta.x > 0.0) ? wp.volumeHalfExtentsAndBeta.xyz
                                                            : float3(wp.volumeCenterAndHalf.w);
    uint freeSnap = surfelMeta[kMetaFreeSnapshot];
    bool highPressure = freeSnap < (maxSurfels / 5u);
    bool criticalPressure = freeSnap < (maxSurfels / 20u);
    uint maxOffscreen = criticalPressure
                            ? 6u
                            : uint(max(highPressure ? sp.lifecycleAndCoverage.y : sp.lifecycleAndCoverage.x, 4.0));

    uint sSceneGen = (state >> 16u) & 0xFFu;
    uint bodySlot = (state >> 24u) & 0xFFu;
    uint maxDynSlot = min(asuint(sp.lifecycleAndCoverage.w), kSurfelMaxDynamicBodies);
    bool floating = false;
    bool litVerChanged = (asuint(s.originAndPad.w) != sp.frameAndFlags.y);
    bool needsUpdate = (state & kSurfelFlagDirty) != 0u || litVerChanged;
    bool queueUrgent = false;

    // Spec 0326 / ADR 0360: Dynamic rigid-body attachment adoption, rigid reprojection, and despawn/teleport recycle.
    if (bodySlot > 0u) {
        if (bodySlot > maxDynSlot) {
            floating = true;
        } else {
            SurfelDynamicBodyGpu body = dynamicBodies[bodySlot];
            uint bFlags = asuint(body.localBoundsMinAndFlags.w);
            if ((bFlags & kSurfelBodyFlagActive) == 0u || (bFlags & kSurfelBodyFlagRecycled) != 0u) {
                floating = true;
            } else if ((bFlags & kSurfelBodyFlagMoved) != 0u) {
                float3 newPos = transformPoint3x4(body.deltaRow0, body.deltaRow1, body.deltaRow2, s.posAndRadius.xyz);
                float3 newN = transformNormal3x3(body.deltaRow0.xyz, body.deltaRow1.xyz, body.deltaRow2.xyz,
                                                 unpackOctNormal16(s.geomAndState.x));
                s.posAndRadius.xyz = newPos;
                s.geomAndState.x = packOctNormal16(newN);
                float4 safeOrig = (sp.projectionOffsetScale.w >= 0.0)
                    ? float4(newPos + newN * sp.camWorldPosAndBias.w, 1.0)
                    : computeMaintainSafeOrigin(wp, newPos, newN, sp.camWorldPosAndBias.w, true);
                float3 newBentN = transformNormal3x3(body.deltaRow0.xyz, body.deltaRow1.xyz, body.deltaRow2.xyz,
                                                     unpackSurfelBentNormal(s.irradianceAndStats.w));
                s.originAndPad.xyz = safeOrig.xyz;
                s.irradianceAndStats.w =
                    packSurfelBentAndConf(newBentN, unpackSurfelBentAo(s.irradianceAndStats.w), saturate(safeOrig.w));
                queueUrgent = true;
            }
        }
    } else if (maxDynSlot > 0u && (flags & kSurfelFrameFlagHasNewlyPromoted) != 0u) {
        float3 oldPos = s.posAndRadius.xyz;
        float3 oldN = unpackOctNormal16(s.geomAndState.x);
        uint bestSlot = 0u;
        float bestVol = 1e30;
        float3 bestPos = oldPos;
        float3 bestN = oldN;
        [loop]
        for (uint slot = 1u; slot <= maxDynSlot; ++slot) {
            SurfelDynamicBodyGpu body = dynamicBodies[slot];
            uint bFlags = asuint(body.localBoundsMinAndFlags.w);
            if ((bFlags & (kSurfelBodyFlagActive | kSurfelBodyFlagNewlyPromoted)) !=
                (kSurfelBodyFlagActive | kSurfelBodyFlagNewlyPromoted)) {
                continue;
            }
            if ((bFlags & kSurfelBodyFlagRecycled) != 0u) continue;
            float3 candPos = transformPoint3x4(body.deltaRow0, body.deltaRow1, body.deltaRow2, oldPos);
            float3 candN = transformNormal3x3(body.deltaRow0.xyz, body.deltaRow1.xyz, body.deltaRow2.xyz, oldN);
            float vol;
            if (pointInsideBodyObb(body, candPos, candN, vol) && vol < bestVol) {
                bestVol = vol;
                bestSlot = slot;
                bestPos = candPos;
                bestN = candN;
            }
        }
        if (bestSlot > 0u) {
            bodySlot = bestSlot;
            state = (state & 0x00FFFFFFu) | (bodySlot << 24u);
            s.posAndRadius.xyz = bestPos;
            s.geomAndState.x = packOctNormal16(bestN);
            float4 safeOrig = (sp.projectionOffsetScale.w >= 0.0)
                ? float4(bestPos + bestN * sp.camWorldPosAndBias.w, 1.0)
                : computeMaintainSafeOrigin(wp, bestPos, bestN, sp.camWorldPosAndBias.w, true);
            float3 newBentN = transformNormal3x3(dynamicBodies[bestSlot].deltaRow0.xyz,
                                                 dynamicBodies[bestSlot].deltaRow1.xyz,
                                                 dynamicBodies[bestSlot].deltaRow2.xyz,
                                                 unpackSurfelBentNormal(s.irradianceAndStats.w));
            s.originAndPad.xyz = safeOrig.xyz;
            s.irradianceAndStats.w =
                packSurfelBentAndConf(newBentN, unpackSurfelBentAo(s.irradianceAndStats.w), saturate(safeOrig.w));
            queueUrgent = true;
        }
    }

    bool outOfVolume = any(abs(s.posAndRadius.xyz - nearCenter) > (nearHalf - float3(0.05)));
    uint ageSinceVisible = (frameIdx >= s.geomAndState.z) ? (frameIdx - s.geomAndState.z) : 0u;
    bool expired = ageSinceVisible > maxOffscreen;

    // Detect static surfels strictly inside a moving body's immediate contact/shadow belt (<= 0.95m):
    // refresh their safeOrigin against the current BOM and route via rotateBudget so dynamic bodies never starve.
    bool nearDynamic = false;
    bool anyDynamicMoved = false;
    if (bodySlot == 0u && maxDynSlot > 0u && !outOfVolume && !expired && !floating) {
        nearDynamic = isPointNearDynamicBody(dynamicBodies, maxDynSlot, s.posAndRadius.xyz, 0.95,
                                             bomRevChanged, anyDynamicMoved);
        if (nearDynamic) {
            state |= kSurfelFlagNearDynamic;
            float3 geoN = unpackOctNormal16(s.geomAndState.x);
            float4 safeOrig = (sp.projectionOffsetScale.w >= 0.0)
                ? float4(s.posAndRadius.xyz + geoN * sp.camWorldPosAndBias.w, 1.0)
                : computeMaintainSafeOrigin(wp, s.posAndRadius.xyz, geoN, sp.camWorldPosAndBias.w, true);
            s.originAndPad.xyz = safeOrig.xyz;
            s.irradianceAndStats.w = updateSurfelSafeOriginConf(s.irradianceAndStats.w, saturate(safeOrig.w));
        } else {
            state &= ~kSurfelFlagNearDynamic;
        }
    } else {
        state &= ~kSurfelFlagNearDynamic;
    }

    if (!outOfVolume && !expired && !floating && bomRevChanged) {
        if (bodySlot > 0u) {
            float3 geoN = unpackOctNormal16(s.geomAndState.x);
            float4 safeOrig = (sp.projectionOffsetScale.w >= 0.0)
                ? float4(s.posAndRadius.xyz + geoN * sp.camWorldPosAndBias.w, 1.0)
                : computeMaintainSafeOrigin(wp, s.posAndRadius.xyz, geoN, sp.camWorldPosAndBias.w, true);
            s.originAndPad.xyz = safeOrig.xyz;
            s.irradianceAndStats.w = updateSurfelSafeOriginConf(s.irradianceAndStats.w, saturate(safeOrig.w));
            queueUrgent = true;
        } else {
            // Verify backing geometry still exists in updated BOM; recycle floating static surfels immediately.
            uint n = max(wp.romaInfo.x, 1u);
            uint wpc = max(wp.romaInfo.y, 1u);
            float3 cellSize = (2.0 * nearHalf) / float(n);
            float3 geoN = unpackOctNormal16(s.geomAndState.x);
            float h = max(dot(abs(geoN), cellSize), 1e-3);
            int3 tmpV;
            bool occAt = bomPointToVoxel(bomWords, s.posAndRadius.xyz, nearCenter, nearHalf, n, wpc, tmpV);
            bool occBack = bomPointToVoxel(bomWords, s.posAndRadius.xyz - geoN * (0.65 * h), nearCenter, nearHalf, n, wpc, tmpV);
            bool occBack2 = bomPointToVoxel(bomWords, s.posAndRadius.xyz - geoN * (1.35 * h), nearCenter, nearHalf, n, wpc, tmpV);
            if (!occAt && !occBack && !occBack2) {
                floating = true;
            } else {
                // Recompute static safeOrigin when BOM changes so previously shadowed/covered surfels recover cleanly.
                float4 safeOrig = (sp.projectionOffsetScale.w >= 0.0)
                    ? float4(s.posAndRadius.xyz + geoN * sp.camWorldPosAndBias.w, 1.0)
                    : computeMaintainSafeOrigin(wp, s.posAndRadius.xyz, geoN, sp.camWorldPosAndBias.w, nearDynamic);
                s.originAndPad.xyz = safeOrig.xyz;
                s.irradianceAndStats.w = updateSurfelSafeOriginConf(s.irradianceAndStats.w, saturate(safeOrig.w));
                if (maxDynSlot == 0u) queueUrgent = true;
            }
        }
    }

    if (sSceneGen != sceneGenLow8 || outOfVolume || expired || floating) {
        s.posAndRadius.w = 0.0;
        s.geomAndState.y = 0u;
        surfelPool[id] = s;
        uint pushSlot;
        InterlockedAdd(surfelMeta[kMetaFreeTop], 1u, pushSlot);
        if (pushSlot < maxSurfels) {
            surfelMeta[kMetaFreeStackBase + pushSlot] = id;
        }
        uint dummy;
        InterlockedAdd(surfelMeta[kMetaRecycleCount], 1u, dummy);
        return;
    }

    int2 tMin, tMax;
    float2 centerPx, halfPx;
    float zView;
    bool visible = computeSurfelTileBoundsDetailed(sp, s.posAndRadius.xyz, s.posAndRadius.w, tMin, tMax,
                                                   centerPx, halfPx, zView);
    bool hasValidIrr = (state & kSurfelFlagHasValidIrr) != 0u;

    if (visible) {
        float3 sN = unpackOctNormal16(s.geomAndState.x);
        bool passesCull = surfelPassesBackfaceAndSizeCull(sp, s.posAndRadius.xyz, s.posAndRadius.w, sN, zView);
        bool anyDepthTile = false;
        float halfDepth = computeSurfelDiskHalfDepth(sp, sN, s.posAndRadius.w);
        uint tilesX = sp.screenAndTiles.z;
        uint tilesY = sp.screenAndTiles.w;
        uint totalTiles = tilesX * tilesY;
        uint depthBase = surfelTileDepthBase(totalTiles);
        if (passesCull) {
            for (int ty = tMin.y; ty <= tMax.y; ++ty) {
                uint rowBase = uint(ty) * tilesX;
                for (int tx = tMin.x; tx <= tMax.x; ++tx) {
                    if (!surfelDiskOverlapsTile(centerPx, halfPx, tx, ty)) continue;
                    uint tileIdx = rowBase + uint(tx);
                    uint db = depthBase + tileIdx * 4u;
                    if (!surfelOverlapsTileDepth(surfelTileScratch[db + 0u], surfelTileScratch[db + 1u],
                                                 surfelTileScratch[db + 2u], surfelTileScratch[db + 3u],
                                                 zView, halfDepth)) {
                        continue;
                    }
                    anyDepthTile = true;
                    if (hasValidIrr) {
                        uint prevCnt;
                        InterlockedAdd(surfelTileScratch[tileIdx], 1u, prevCnt);
                    }
                }
            }

            // Spec 0326 R3 + Spec 0332 R5: Recycle unattached front-facing surfels floating in empty air or on
            // strongly deforming skinned surfaces (per-pixel 3x3 depth + motion catches intra-tile limb motion).
            if (bodySlot == 0u && tilesX > 0u && tilesY > 0u) {
                float3 toCam = sp.camWorldPosAndBias.xyz - s.posAndRadius.xyz;
                float camDist = length(toCam);
                bool frontFacing = dot(sN, toCam) > (0.20 * camDist);
                float emptyMargin = max(0.08 * zView, 0.08);
                bool recycleDynamicEmpty = false;
                if (!anyDepthTile && frontFacing) {
                    uint cTx = min(uint(max(centerPx.x, 0.0)) >> 4u, tilesX - 1u);
                    uint cTy = min(uint(max(centerPx.y, 0.0)) >> 4u, tilesY - 1u);
                    uint cDb = depthBase + (cTy * tilesX + cTx) * 4u;
                    uint cValid = surfelTileScratch[cDb + 3u];
                    float cZMin = asfloat(surfelTileScratch[cDb + 0u]);
                    recycleDynamicEmpty = (cValid == 0u) || ((zView + halfDepth + emptyMargin) < cZMin);
                }
                if (!recycleDynamicEmpty && (flags & kSurfelFrameFlagHasMotionVectors) != 0u && frontFacing) {
                    int2 ext = int2(sp.screenAndTiles.xy);
                    int2 px = clamp(int2(centerPx), int2(0), ext - 1);
                    float minZ3x3 = 1e9;
                    [unroll] for (int dy = -1; dy <= 1; ++dy) {
                        [unroll] for (int dx = -1; dx <= 1; ++dx) {
                            int2 q = clamp(px + int2(dx, dy), int2(0), ext - 1);
                            float qd = sceneDepth.Load(int3(q, 0));
                            if (qd < 1.0) {
                                float qz = surfelLinearViewDepth(sp, qd);
                                if (isfinite(qz) && qz > 0.0) minZ3x3 = min(minZ3x3, qz);
                            }
                        }
                    }
                    if ((zView + halfDepth + emptyMargin) < minZ3x3) {
                        recycleDynamicEmpty = true;
                    } else {
                        float2 mv = motionVectors.Load(int3(px, 0));
                        if (isfinite(mv.x) && isfinite(mv.y) && mv.x > -2.5) {
                            float cd = sceneDepth.Load(int3(px, 0));
                            float cz = (cd < 1.0) ? surfelLinearViewDepth(sp, cd) : 1e9;
                            if (abs(zView - cz) <= emptyMargin + halfDepth) {
                                float mvPx = length(mv * float2(ext));
                                if (mvPx > 3.5) {
                                    recycleDynamicEmpty = true;
                                } else if (mvPx > 1.0) {
                                    state |= kSurfelFlagNearDynamic;
                                    nearDynamic = true;
                                    needsUpdate = true;
                                    queueUrgent = true;
                                }
                            }
                        }
                    }
                }
                if (recycleDynamicEmpty) {
                    s.posAndRadius.w = 0.0;
                    s.geomAndState.y = 0u;
                    surfelPool[id] = s;
                    uint pushSlot;
                    InterlockedAdd(surfelMeta[kMetaFreeTop], 1u, pushSlot);
                    if (pushSlot < maxSurfels) {
                        surfelMeta[kMetaFreeStackBase + pushSlot] = id;
                    }
                    uint dummyRec;
                    InterlockedAdd(surfelMeta[kMetaRecycleCount], 1u, dummyRec);
                    return;
                }
            }
        }

        state |= kSurfelFlagVisible;
        if (anyDepthTile || bodySlot > 0u || !hasValidIrr) {
            s.geomAndState.z = frameIdx;
        }
        uint dummyVis;
        InterlockedAdd(surfelMeta[kMetaVisibleCount], 1u, dummyVis);

        // 3-partition updateQueue: [0..spawnBudget) reserved for surfel_spawn, [spawnBudget..priorityBudget) for
        // urgent maintain (!hasValidIrr/needsUpdate), [priorityBudget..maxUpdates) for warm/sticky/rotation & overflow.
        uint maxUpdates = min(sp.poolAndBudget.z, kSurfelMaxUpdates);
        uint priorityBudget = min(sp.poolAndBudget.w, maxUpdates);
        uint spawnBudget = priorityBudget / 2u;
        uint maintPrioBudget = priorityBudget - spawnBudget;
        uint rotateBudget = maxUpdates - priorityBudget;
        uint stickyCd = (state >> 5u) & 7u;
        uint samples = decodeSurfelSampleAge(state);
        uint ageSinceLit = (frameIdx >= s.geomAndState.w) ? (frameIdx - s.geomAndState.w) : 0u;

        uint activeEst = (maxSurfels > freeSnap) ? (maxSurfels - freeSnap) : 0u;
        uint activeGroupsEst = max((activeEst + 63u) >> 6u, 1u);
        uint groupQuota = max((rotateBudget + activeGroupsEst - 1u) / activeGroupsEst, 1u);
        bool tightRotate = (rotateBudget < 128u);

        bool isUrgent = (!hasValidIrr) || needsUpdate || queueUrgent;
        bool isWarmup = samples < 4u;
        bool dynamicLight = (flags & 8u) != 0u;
        uint rotateMask = dynamicLight ? 3u : 7u;
        uint rotateAge = dynamicLight ? 3u : 8u;
        bool stickyAllowed = (stickyCd > 0u) && (ageSinceLit >= (tightRotate ? rotateAge : 2u));
        bool isWarmOrSticky = (samples < 6u) ||
                              (((samples < 20u && !tightRotate) || nearDynamic) && (ageSinceLit >= 2u)) ||
                              stickyAllowed;
        if (anyDepthTile || !hasValidIrr) {
            bool queued = false;
            if ((isUrgent || isWarmup) && maintPrioBudget > 0u) {
                uint qSlot;
                InterlockedAdd(surfelMeta[kMetaUpdatePriorityCount], 1u, qSlot);
                if (qSlot < maintPrioBudget) {
                    surfelMeta[kMetaUpdateQueueBase + spawnBudget + qSlot] = id;
                    queued = true;
                }
            }
            uint stableKey = surfelStableKey(s.posAndRadius.xyz, s.geomAndState.x);
            bool modEligible = (((stableKey + frameIdx) & rotateMask) == 0u) &&
                               (!tightRotate || ageSinceLit >= rotateAge);
            if (!queued && rotateBudget > 0u &&
                (isUrgent || isWarmOrSticky || modEligible || ageSinceLit >= rotateAge)) {
                uint localSlot;
                InterlockedAdd(gRotateTaken, 1u, localSlot);
                if (localSlot < groupQuota) {
                    uint rSlot;
                    InterlockedAdd(surfelMeta[kMetaUpdateRotateCount], 1u, rSlot);
                    if (rSlot < rotateBudget) {
                        surfelMeta[kMetaUpdateQueueBase + priorityBudget + rSlot] = id;
                    }
                }
            }
        }
    } else {
        state &= ~kSurfelFlagVisible;
    }

    uint dummyAct;
    InterlockedAdd(surfelMeta[kMetaActiveCount], 1u, dummyAct);
    if (needsUpdate) state |= kSurfelFlagDirty;
    s.geomAndState.y = state;
    surfelPool[id] = s;
}

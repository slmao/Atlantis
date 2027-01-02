// Word-masked ROMA-2Z bit-scan, BOM-DDA ablation, and popcount surface-cache lookup (Specs 0260/0265).

static const uint kTraceEscape = 0u;
static const uint kTraceHit = 1u;
static const uint kTraceOutside = 2u;
static const uint kTraceInvalid = 3u;
static const uint kTraceMaxSteps = 4u;

struct RomaTraceHit {
    uint status;
    float tWorld;
    float confidence;
    int3 cell;            // (colX, colY, hitZ) for ROMA, or (vx, vy, vz) for BOM-DDA
    bool originOccupied;  // Spec 0385 R1: true only when exact un-shifted origin (tEnter==0) lies in an occupied voxel
};

RomaTraceHit traceRomaAxis(StructuredBuffer<uint> romaWords, RomaAxisGpu axis, uint axisIndex,
                           uint n, uint wpc, float3 origin, int signDir) {
    RomaTraceHit res;
    res.status = kTraceEscape;
    res.tWorld = 1e30;
    res.confidence = 1.0;
    res.cell = int3(0, 0, 0);
    res.originOccupied = false;

    float3 rel = origin - axis.centerAndHalf.xyz;
    float halfN = 0.5 * float(n);
    int x = int(floor(dot(rel, axis.uAndDu.xyz) / axis.uAndDu.w + halfN));
    int y = int(floor(dot(rel, axis.vAndDv.xyz) / axis.vAndDv.w + halfN));
    if (x < 0 || x >= int(n) || y < 0 || y >= int(n)) {
        res.status = kTraceOutside;
        return res;
    }

    float z = dot(rel, axis.wAndDw.xyz) / axis.wAndDw.w + halfN;
    int start = (signDir > 0) ? int(ceil(z - 0.5)) : int(floor(z - 0.5));
    if (signDir > 0) {
        if (start >= int(n)) return res;
        if (start < 0) start = 0;
    } else {
        if (start < 0) return res;
        if (start >= int(n)) start = int(n) - 1;
    }

    uint axisStride = n * n * wpc;
    uint colBase = axisIndex * axisStride + (uint(x) + n * uint(y)) * wpc;
    uint word = uint(start) >> 5u;
    uint bit = uint(start) & 31u;
    uint mask = (signDir > 0) ? (0xFFFFFFFFu << bit) : (0xFFFFFFFFu >> (31u - bit));

    [unroll]
    for (int step = 0; step < 4; ++step) {
        if (word >= wpc) break;
        uint q = romaWords[colBase + word] & mask;
        if (q != 0u) {
            uint localBit = (signDir > 0) ? firstbitlow(q) : firstbithigh(q);
            int hitIdx = int(word * 32u + localBit);
            res.status = kTraceHit;
            res.tWorld = max(0.0, float(signDir) * (float(hitIdx) + 0.5 - z) * axis.wAndDw.w);
            res.cell = int3(x, y, hitIdx);
            return res;
        }
        word = (signDir > 0) ? (word + 1u) : (word - 1u);
        mask = 0xFFFFFFFFu;
    }
    return res;
}

// Spec 0265/0280/0385/0391 / ADR 0416: Slab-clipped 3D Amanatides-Woo BOM-DDA with parallel-axis handling,
// exact tEnter entry, simultaneous tie-crossing, positive-interval tMaxLimit check, and interior-only originOccupied.
bool bomVoxelBitOccupied(StructuredBuffer<uint> bomWords, int3 v, uint n, uint wpc) {
    uint base = (uint(v.x) + n * uint(v.y)) * wpc;
    return (((bomWords[base + (uint(v.z) >> 5u)] >> (uint(v.z) & 31u)) & 1u) != 0u);
}

RomaTraceHit traceBomDdaBounded(StructuredBuffer<uint> bomWords, float3 center, float3 halfExtents,
                                uint n, uint wpc, float3 origin, float3 dir, uint maxSteps,
                                float tMaxLimit = 1e30) {
    RomaTraceHit res;
    res.status = kTraceEscape;
    res.tWorld = 1e30;
    res.confidence = 1.0;
    res.cell = int3(0, 0, 0);
    res.originOccupied = false;

    if (n == 0u || wpc == 0u || !all(isfinite(center)) || !all(isfinite(halfExtents)) ||
        any(halfExtents <= float3(0.0)) || !all(isfinite(origin)) || !all(isfinite(dir)) || !isfinite(tMaxLimit)) {
        res.status = kTraceOutside;
        return res;
    }
    float dirLen2 = dot(dir, dir);
    if (!isfinite(dirLen2) || dirLen2 <= 1e-24) {
        res.status = kTraceOutside;
        return res;
    }
    float3 d = dir * rsqrt(dirLen2);
    float3 bMin = center - halfExtents;
    float3 bMax = center + halfExtents;

    static const float kParEps = 1e-12;
    float tEnter = 0.0;
    float tExit = 1e30;
    bool parX = abs(d.x) <= kParEps;
    bool parY = abs(d.y) <= kParEps;
    bool parZ = abs(d.z) <= kParEps;
    if ((parX && (origin.x <= bMin.x || origin.x >= bMax.x)) ||
        (parY && (origin.y <= bMin.y || origin.y >= bMax.y)) ||
        (parZ && (origin.z <= bMin.z || origin.z >= bMax.z))) {
        res.status = kTraceOutside;
        return res;
    }

    float3 invDir = float3(parX ? 0.0 : (1.0 / d.x),
                           parY ? 0.0 : (1.0 / d.y),
                           parZ ? 0.0 : (1.0 / d.z));
    if (!parX) {
        float tx0 = (bMin.x - origin.x) * invDir.x;
        float tx1 = (bMax.x - origin.x) * invDir.x;
        tEnter = max(tEnter, min(tx0, tx1));
        tExit = min(tExit, max(tx0, tx1));
    }
    if (!parY) {
        float ty0 = (bMin.y - origin.y) * invDir.y;
        float ty1 = (bMax.y - origin.y) * invDir.y;
        tEnter = max(tEnter, min(ty0, ty1));
        tExit = min(tExit, max(ty0, ty1));
    }
    if (!parZ) {
        float tz0 = (bMin.z - origin.z) * invDir.z;
        float tz1 = (bMax.z - origin.z) * invDir.z;
        tEnter = max(tEnter, min(tz0, tz1));
        tExit = min(tExit, max(tz0, tz1));
    }
    if (tExit <= tEnter) {
        res.status = kTraceOutside;
        return res;
    }
    float tStop = min(tExit, tMaxLimit);
    if (tStop <= tEnter) {
        return res;
    }

    float3 h = (2.0 * halfExtents) / float(n);
    float3 pEnter = (tEnter > 0.0) ? (origin + d * tEnter) : origin;
    float3 u = (pEnter - bMin) / h;
    int3 v = clamp(int3(floor(u)), int3(0), int3(int(n) - 1));
    int3 stepDir = int3(parX ? 0 : (d.x > 0.0 ? 1 : -1),
                        parY ? 0 : (d.y > 0.0 ? 1 : -1),
                        parZ ? 0 : (d.z > 0.0 ? 1 : -1));
    int3 boundOff = int3(stepDir.x > 0 ? 1 : 0, stepDir.y > 0 ? 1 : 0, stepDir.z > 0 ? 1 : 0);
    float3 nextBound = bMin + float3(v + boundOff) * h;
    float3 tMax = float3(parX ? 1e30 : ((nextBound.x - origin.x) * invDir.x),
                         parY ? 1e30 : ((nextBound.y - origin.y) * invDir.y),
                         parZ ? 1e30 : ((nextBound.z - origin.z) * invDir.z));

    bool onBoundary = (tEnter > 0.0);
    float entryEps = (tEnter > 0.0) ? (4e-7 * max(1.0, abs(tEnter))) : 0.0;
    // Align exact face-boundary entries (and 1-ULP rounding at slab entry) with the voxel the ray actually enters.
    if (stepDir.x != 0 && tMax.x <= tEnter + entryEps) {
        onBoundary = true;
        v.x += stepDir.x;
        if (v.x < 0 || v.x >= int(n)) return res;
        tMax.x = (bMin.x + float(v.x + boundOff.x) * h.x - origin.x) * invDir.x;
    }
    if (stepDir.y != 0 && tMax.y <= tEnter + entryEps) {
        onBoundary = true;
        v.y += stepDir.y;
        if (v.y < 0 || v.y >= int(n)) return res;
        tMax.y = (bMin.y + float(v.y + boundOff.y) * h.y - origin.y) * invDir.y;
    }
    if (stepDir.z != 0 && tMax.z <= tEnter + entryEps) {
        onBoundary = true;
        v.z += stepDir.z;
        if (v.z < 0 || v.z >= int(n)) return res;
        tMax.z = (bMin.z + float(v.z + boundOff.z) * h.z - origin.z) * invDir.z;
    }
    if (!onBoundary) {
        // An origin lying strictly on a voxel face entering an occupied cell reports tWorld=0 with originOccupied=false.
        float3 cellMin = bMin + float3(v) * h;
        float3 cellMax = cellMin + h;
        float3 faceEps = float3(1.2e-7) * max(float3(1.0), abs(origin));
        if (any(abs(origin - cellMin) <= faceEps) || any(abs(origin - cellMax) <= faceEps)) {
            onBoundary = true;
        }
    }

    float tCurr = tEnter;
    for (uint s = 0u; s < maxSteps; ++s) {
        float tNext = min(tMax.x, min(tMax.y, tMax.z));
        if (max(tCurr, tEnter) < min(tNext, tStop)) {
            if (bomVoxelBitOccupied(bomWords, v, n, wpc)) {
                res.status = kTraceHit;
                res.tWorld = max(0.0, tCurr);
                res.cell = v;
                res.originOccupied = (s == 0u && tEnter == 0.0 && !onBoundary);
                return res;
            }
        }
        // Advance all axes tied within FP32 ULP tolerance so diagonal corner grazes never false-hit adjacent cells.
        float tieEps = 4e-7 * max(1.0, abs(tNext));
        bool advX = !parX && (tMax.x <= tNext + tieEps);
        bool advY = !parY && (tMax.y <= tNext + tieEps);
        bool advZ = !parZ && (tMax.z <= tNext + tieEps);
        if (!advX && !advY && !advZ) {
            if (tMax.x <= tMax.y && tMax.x <= tMax.z) advX = true;
            else if (tMax.y <= tMax.z) advY = true;
            else advZ = true;
        }
        tCurr = tNext;
        if (advX) {
            v.x += stepDir.x;
            if (v.x < 0 || v.x >= int(n)) return res;
            tMax.x = (bMin.x + float(v.x + boundOff.x) * h.x - origin.x) * invDir.x;
        }
        if (advY) {
            v.y += stepDir.y;
            if (v.y < 0 || v.y >= int(n)) return res;
            tMax.y = (bMin.y + float(v.y + boundOff.y) * h.y - origin.y) * invDir.y;
        }
        if (advZ) {
            v.z += stepDir.z;
            if (v.z < 0 || v.z >= int(n)) return res;
            tMax.z = (bMin.z + float(v.z + boundOff.z) * h.z - origin.z) * invDir.z;
        }
        if (tCurr >= tStop) return res;
    }
    // Check the exit boundary cell v once using the exact same positive-interval and tStop rule.
    float tNextCap = min(tMax.x, min(tMax.y, tMax.z));
    if (max(tCurr, tEnter) < min(tNextCap, tStop) && bomVoxelBitOccupied(bomWords, v, n, wpc)) {
        res.status = kTraceHit;
        res.tWorld = max(0.0, tCurr);
        res.cell = v;
        res.originOccupied = (maxSteps == 0u && tEnter == 0.0 && !onBoundary);
        return res;
    }
    if (tNextCap >= tStop) {
        return res;
    }
    res.status = kTraceMaxSteps;
    res.tWorld = max(0.0, tCurr);
    res.cell = v;
    return res;
}

RomaTraceHit traceBomDda(StructuredBuffer<uint> bomWords, float3 center, float3 halfExtents,
                         uint n, uint wpc, float3 origin, float3 dir) {
    return traceBomDdaBounded(bomWords, center, halfExtents, n, wpc, origin, dir, n * 3u);
}

bool bomPointToVoxel(StructuredBuffer<uint> bomWords, float3 p, float3 center, float3 halfExtents,
                     uint n, uint wpc, out int3 outVoxel) {
    outVoxel = int3(0, 0, 0);
    float3 q = p - center;
    if (any(abs(q) >= halfExtents)) return false;
    int3 v = clamp(int3((q + halfExtents) / (2.0 * halfExtents) * float(n)), int3(0), int3(int(n) - 1));
    uint base = (uint(v.x) + n * uint(v.y)) * wpc;
    if (((bomWords[base + (uint(v.z) >> 5u)] >> (uint(v.z) & 31u)) & 1u) == 0u) return false;
    outVoxel = v;
    return true;
}

// O(1) prefix-sum + popcount surface record lookup with surface normal output & optional Pure-GI-card emission strip.
float4 lookupSurfaceCacheVoxelWithNormalEx(StructuredBuffer<uint> bomWords, StructuredBuffer<uint> columnOffsets,
                                           StructuredBuffer<SurfaceVoxelStatic> surfaceStatic,
                                           StructuredBuffer<uint> surfaceLitRadiance,
                                           int3 v, uint n, uint wpc, uint maxRecords, float3 rayDir,
                                           bool stripPureGiCardEmissive, out float3 outSurfN) {
    outSurfN = float3(0.0);
    if (v.x < 0 || v.y < 0 || v.z < 0 || v.x >= int(n) || v.y >= int(n) || v.z >= int(n)) return float4(0.0);
    uint colIdx = uint(v.x) + n * uint(v.y);
    uint base = colIdx * wpc;
    uint zWord = uint(v.z) >> 5u;
    uint zBit = uint(v.z) & 31u;
    if (((bomWords[base + zWord] >> zBit) & 1u) == 0u) return float4(0.0);

    uint rank = 0u;
    for (uint w = 0u; w < 4u; ++w) {
        if (w >= zWord) break;
        rank += countbits(bomWords[base + w]);
    }
    uint lowMask = zBit > 0u ? ((1u << zBit) - 1u) : 0u;
    rank += countbits(bomWords[base + zWord] & lowMask);

    uint recIdx = columnOffsets[colIdx] + rank;
    if (recIdx >= maxRecords) return float4(0.0);

    SurfaceVoxelStatic st = surfaceStatic[recIdx];
    float3 surfN = unpackOctNormal16(st.octNormal);
    outSurfN = surfN;
    uint flags = (st.albedoAndFlags >> 24u) & 0xFFu;
    bool doubleSided = (flags & 1u) != 0u;
    bool conflict = (flags & 2u) != 0u;
    float facing = dot(surfN, -rayDir);
    if (!doubleSided && facing < -0.15) {
        // Strictly back-facing wall hit: block light leak with valid dark hit.
        return float4(0.0, 0.0, 0.0, 0.65);
    }
    float3 rad = unpackRgb9e5(surfaceLitRadiance[recIdx]);
    if (stripPureGiCardEmissive && (flags & kSurfaceVoxelFlagPureGiCard) != 0u) {
        // Spec 0363 / ADR 0396 D2: strip card direct emission handled analytically by NEE; keep mixed wall bounce.
        rad = max(rad - unpackRgb9e5(st.emissiveRgb9e5), float3(0.0));
    }
    if (!all(isfinite(rad))) rad = float3(0.0);
    float conf = conflict ? 0.6 : 1.0;
    return float4(max(rad, float3(0.0)), conf);
}

float4 lookupSurfaceCacheVoxelWithNormal(StructuredBuffer<uint> bomWords, StructuredBuffer<uint> columnOffsets,
                                         StructuredBuffer<SurfaceVoxelStatic> surfaceStatic,
                                         StructuredBuffer<uint> surfaceLitRadiance,
                                         int3 v, uint n, uint wpc, uint maxRecords, float3 rayDir,
                                         out float3 outSurfN) {
    return lookupSurfaceCacheVoxelWithNormalEx(bomWords, columnOffsets, surfaceStatic, surfaceLitRadiance,
                                               v, n, wpc, maxRecords, rayDir, false, outSurfN);
}

// O(1) prefix-sum + popcount surface record lookup (Spec 0265 / ADR 0302 D2).
float4 lookupSurfaceCacheVoxelEx(StructuredBuffer<uint> bomWords, StructuredBuffer<uint> columnOffsets,
                                 StructuredBuffer<SurfaceVoxelStatic> surfaceStatic,
                                 StructuredBuffer<uint> surfaceLitRadiance,
                                 int3 v, uint n, uint wpc, uint maxRecords, float3 rayDir,
                                 bool stripPureGiCardEmissive) {
    float3 ignoredN;
    return lookupSurfaceCacheVoxelWithNormalEx(bomWords, columnOffsets, surfaceStatic, surfaceLitRadiance,
                                               v, n, wpc, maxRecords, rayDir, stripPureGiCardEmissive, ignoredN);
}

float4 lookupSurfaceCacheVoxel(StructuredBuffer<uint> bomWords, StructuredBuffer<uint> columnOffsets,
                               StructuredBuffer<SurfaceVoxelStatic> surfaceStatic,
                               StructuredBuffer<uint> surfaceLitRadiance,
                               int3 v, uint n, uint wpc, uint maxRecords, float3 rayDir) {
    return lookupSurfaceCacheVoxelEx(bomWords, columnOffsets, surfaceStatic, surfaceLitRadiance,
                                     v, n, wpc, maxRecords, rayDir, false);
}

// Spec 0363 / ADR 0396 D3: O(1) bit-2 Pure GI Card shell check for shadow-ray self-occlusion guard.
bool voxelHasPureGiCardFlag(StructuredBuffer<uint> bomWords, StructuredBuffer<uint> columnOffsets,
                            StructuredBuffer<SurfaceVoxelStatic> surfaceStatic,
                            int3 v, uint n, uint wpc, uint maxRecords) {
    if (v.x < 0 || v.y < 0 || v.z < 0 || v.x >= int(n) || v.y >= int(n) || v.z >= int(n)) return false;
    uint colIdx = uint(v.x) + n * uint(v.y);
    uint base = colIdx * wpc;
    uint zWord = uint(v.z) >> 5u;
    uint zBit = uint(v.z) & 31u;
    if (((bomWords[base + zWord] >> zBit) & 1u) == 0u) return false;
    uint rank = 0u;
    for (uint w = 0u; w < 4u; ++w) {
        if (w >= zWord) break;
        rank += countbits(bomWords[base + w]);
    }
    uint lowMask = zBit > 0u ? ((1u << zBit) - 1u) : 0u;
    rank += countbits(bomWords[base + zWord] & lowMask);
    uint recIdx = columnOffsets[colIdx] + rank;
    if (recIdx >= maxRecords) return false;
    return (((surfaceStatic[recIdx].albedoAndFlags >> 24u) & kSurfaceVoxelFlagPureGiCard) != 0u);
}

// Front-to-back 2Z source-voxel verification for ROMA hits or direct voxel lookup for BOM-DDA.
float4 evaluateSurfaceCacheHitEx(WorldProbeParams params, RomaAxisGpu axis, RomaTraceHit hit, int signDir,
                                 float3 rayDir, StructuredBuffer<uint> bomWords,
                                 StructuredBuffer<uint> columnOffsets,
                                 StructuredBuffer<SurfaceVoxelStatic> surfaceStatic,
                                 StructuredBuffer<uint> surfaceLitRadiance, bool stripPureGiCardEmissive) {
    uint n = params.romaInfo.x;
    uint wpc = params.romaInfo.y;
    uint maxRecords = params.surfaceCacheInfo.x;
    if (maxRecords == 0u) return float4(0.0);

    int3 voxel = hit.cell;
    if (params.surfaceCacheInfo.z == 0u) {
        // ROMA-2Z: reconstruct rotated cell center and check front-then-back 2Z samples in BOM.
        float halfN = 0.5 * float(n);
        float3 center = axis.centerAndHalf.xyz;
        float3 halfExtents = params.volumeHalfExtentsAndBeta.x > 0.0 ? params.volumeHalfExtentsAndBeta.xyz
                                                                     : float3(axis.centerAndHalf.w);
        float3 a = center + axis.uAndDu.xyz * ((float(hit.cell.x) + 0.5 - halfN) * axis.uAndDu.w) +
                   axis.vAndDv.xyz * ((float(hit.cell.y) + 0.5 - halfN) * axis.vAndDv.w) +
                   axis.wAndDw.xyz * ((float(hit.cell.z) + 0.5 - halfN) * axis.wAndDw.w);
        float3 step2Z = axis.wAndDw.xyz * (0.25 * axis.wAndDw.w * float(signDir));
        if (!bomPointToVoxel(bomWords, a - step2Z, center, halfExtents, n, wpc, voxel) &&
            !bomPointToVoxel(bomWords, a + step2Z, center, halfExtents, n, wpc, voxel) &&
            !bomPointToVoxel(bomWords, a, center, halfExtents, n, wpc, voxel)) {
            return float4(0.0);
        }
    }
    return lookupSurfaceCacheVoxelEx(bomWords, columnOffsets, surfaceStatic, surfaceLitRadiance,
                                     voxel, n, wpc, maxRecords, rayDir, stripPureGiCardEmissive);
}

float4 evaluateSurfaceCacheHit(WorldProbeParams params, RomaAxisGpu axis, RomaTraceHit hit, int signDir,
                               float3 rayDir, StructuredBuffer<uint> bomWords,
                               StructuredBuffer<uint> columnOffsets,
                               StructuredBuffer<SurfaceVoxelStatic> surfaceStatic,
                               StructuredBuffer<uint> surfaceLitRadiance) {
    return evaluateSurfaceCacheHitEx(params, axis, hit, signDir, rayDir, bomWords, columnOffsets,
                                     surfaceStatic, surfaceLitRadiance, false);
}

// Spec 0365/0385 R3: Bounded BOM-DDA segment visibility for analytic Area Lights with tLimit early-out (0=occluded, 1=visible).
float traceAreaLightBomShadow(StructuredBuffer<uint> bomWords, float3 center, float3 halfExtents,
                              uint n, uint wpc, float3 origin, float3 targetPt, float voxelH, uint maxSteps) {
    float3 toTarget = targetPt - origin;
    float dist = length(toTarget);
    float margin = max(voxelH, 1e-3);
    float tLimit = dist - 1.5 * margin;
    if (!isfinite(dist) || dist <= 1e-4 || tLimit <= 0.25 * margin) return 1.0;
    RomaTraceHit hit =
        traceBomDdaBounded(bomWords, center, halfExtents, n, wpc, origin, toTarget / dist, maxSteps, tLimit);
    return (hit.status == kTraceHit && hit.tWorld < tLimit) ? 0.0 : 1.0;
}

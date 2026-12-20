// Analytical Cornell surface verification and 32x32 RGBA16F radiance lookup (Spec 0260 / ADR 0297 D3).

struct SurfaceRadianceSample {
    float3 radiance;
    float confidence;
};

float3 sampleSurfaceAtlasBilinear(StructuredBuffer<uint2> atlasTexels, uint surfaceId, uint atlasRes, float2 uv) {
    float maxCoord = float(atlasRes - 1u);
    float2 c = clamp(uv, 0.0, 1.0) * maxCoord;
    uint x0 = uint(floor(c.x));
    uint y0 = uint(floor(c.y));
    uint x1 = min(x0 + 1u, atlasRes - 1u);
    uint y1 = min(y0 + 1u, atlasRes - 1u);
    float2 f = c - float2(float(x0), float(y0));
    uint base = surfaceId * atlasRes * atlasRes;
    float3 c00 = unpackHalf4(atlasTexels[base + y0 * atlasRes + x0]).rgb;
    float3 c10 = unpackHalf4(atlasTexels[base + y0 * atlasRes + x1]).rgb;
    float3 c01 = unpackHalf4(atlasTexels[base + y1 * atlasRes + x0]).rgb;
    float3 c11 = unpackHalf4(atlasTexels[base + y1 * atlasRes + x1]).rgb;
    return lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);
}

bool insideEmitterPatch(WorldProbeParams params, float3 p) {
    float3 q = p - params.emitterCenterAndHalfU.xyz;
    if (abs(q.y) > 0.04) return false;
    return abs(dot(q, params.emitterUAndHalfV.xyz)) <= params.emitterCenterAndHalfU.w + 1e-4 &&
           abs(dot(q, params.emitterVAndScale.xyz)) <= params.emitterUAndHalfV.w + 1e-4;
}

SurfaceRadianceSample evaluateCornellHitRadiance(WorldProbeParams params,
                                                 StructuredBuffer<CornellRectGpu> rects,
                                                 StructuredBuffer<uint2> atlasTexels,
                                                 float3 origin, float3 dir, float tRoma) {
    SurfaceRadianceSample outSample;
    outSample.radiance = float3(0.0);
    outSample.confidence = 0.0;

    uint rectCount = params.romaInfo.z;
    uint atlasRes = params.romaInfo.w;
    if (rectCount == 0u || atlasRes == 0u) return outSample;

    float h = (2.0 * params.volumeCenterAndHalf.w) / max(float(params.romaInfo.x), 1.0);
    float window = 3.5 * h;

    // 1. Local analytical plane re-intersection near ROMA hit distance.
    float bestDelta = 1e30;
    int bestIdx = -1;
    float2 bestUv = float2(0.5);
    float3 bestHitPos = origin + dir * tRoma;

    for (uint i = 0u; i < rectCount; ++i) {
        CornellRectGpu r = rects[i];
        float3 n = r.normalAndFlags.xyz;
        float dn = dot(dir, n);
        if (abs(dn) < 1e-6) continue;
        float t = dot(r.centerAndHalfU.xyz - origin, n) / dn;
        if (t <= 1e-4) continue;
        float delta = abs(t - tRoma);
        if (delta > window) continue;
        float3 hitP = origin + dir * t;
        float3 q = hitP - r.centerAndHalfU.xyz;
        float qu = dot(q, r.uAndHalfV.xyz);
        float qv = dot(q, r.vAndSurfaceId.xyz);
        float hu = r.centerAndHalfU.w;
        float hv = r.uAndHalfV.w;
        if (abs(qu) > hu + 1e-3 || abs(qv) > hv + 1e-3) continue;
        if (delta < bestDelta) {
            bestDelta = delta;
            bestIdx = int(i);
            bestUv = float2(0.5 + qu / (2.0 * hu), 0.5 + qv / (2.0 * hv));
            bestHitPos = hitP;
        }
    }

    // 2. Fallback to nearest surface within 2.5h when grazing a box corner.
    float conf = 1.0;
    if (bestIdx < 0) {
        float3 approxP = origin + dir * tRoma;
        float bestDistSq = (2.5 * h) * (2.5 * h);
        for (uint i = 0u; i < rectCount; ++i) {
            CornellRectGpu r = rects[i];
            float3 q = approxP - r.centerAndHalfU.xyz;
            float hu = r.centerAndHalfU.w;
            float hv = r.uAndHalfV.w;
            float cu = clamp(dot(q, r.uAndHalfV.xyz), -hu, hu);
            float cv = clamp(dot(q, r.vAndSurfaceId.xyz), -hv, hv);
            float3 closest = r.centerAndHalfU.xyz + r.uAndHalfV.xyz * cu + r.vAndSurfaceId.xyz * cv;
            float3 diff = approxP - closest;
            float d2 = dot(diff, diff);
            if (d2 < bestDistSq) {
                bestDistSq = d2;
                bestIdx = int(i);
                bestUv = float2(0.5 + cu / (2.0 * hu), 0.5 + cv / (2.0 * hv));
                bestHitPos = closest;
                conf = 0.5;
            }
        }
    }

    if (bestIdx < 0) return outSample;
    CornellRectGpu hitRect = rects[bestIdx];
    uint flags = asuint(hitRect.normalAndFlags.w);
    if ((flags & 1u) != 0u && insideEmitterPatch(params, bestHitPos)) {
        // Primary direct lighting owns emitter Le; indirect bounce excludes it.
        outSample.radiance = float3(0.0);
        outSample.confidence = 1.0;
        return outSample;
    }

    uint sid = asuint(hitRect.vAndSurfaceId.w);
    float3 rad = sampleSurfaceAtlasBilinear(atlasTexels, sid, atlasRes, bestUv) * params.emitterVAndScale.w;
    outSample.radiance = max(rad, float3(0.0));
    outSample.confidence = conf;
    return outSample;
}

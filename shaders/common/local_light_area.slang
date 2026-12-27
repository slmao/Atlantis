// Spec 0342 / ADR 0376 D2: Analytic rectangular Area Lights packed in WorldProbeParams slots [2..7].
// Pure Vulkan 1.0 OpCapability Shader (no LUT textures, no CameraUniform edits).
#ifndef ATLANTIS_LOCAL_LIGHT_AREA_SLANG
#define ATLANTIS_LOCAL_LIGHT_AREA_SLANG

#include "../diffuse_gi/roma_common.slang"

static const uint kMaxAreaLights = 16u;
static const uint kAreaLightFlagTwoSided = 1u;
static const uint kAreaLightFlagAffectDirect = 2u;
static const uint kAreaLightFlagAffectGi = 4u;

struct AreaLightGpu {
    float4 centerAndHalfW;  // xyz = world center, w = halfWidth (> 0)
    float4 rightAndHalfH;   // xyz = unit right tangent U, w = halfHeight (> 0)
    float4 upAndRange;      // xyz = unit up tangent V (front N = cross(right, up)), w = cutoff range (> 0)
    float4 colorAndFlags;   // xyz = linear RGB * intensity, w = asfloat(flags)
};

// Unpack 64-byte AreaLightGpu[idx] from WorldProbeParams slots [2..7] (3 lights per 192-byte slot).
AreaLightGpu loadAreaLight(StructuredBuffer<WorldProbeParams> paramsBuf, uint idx) {
    uint slot = 2u + (idx / 3u);
    uint sub = idx - (idx / 3u) * 3u;
    WorldProbeParams p = paramsBuf[slot];
    AreaLightGpu outL;
    if (sub == 0u) {
        outL.centerAndHalfW = p.gridOriginAndSpacing;
        outL.rightAndHalfH = asfloat(p.gridDimsAndTotal);
        outL.upAndRange = p.volumeCenterAndHalf;
        outL.colorAndFlags = asfloat(p.romaInfo);
    } else if (sub == 1u) {
        outL.centerAndHalfW = p.emitterCenterAndHalfU;
        outL.rightAndHalfH = p.emitterUAndHalfV;
        outL.upAndRange = p.emitterVAndScale;
        outL.colorAndFlags = p.probeTuning;
    } else {
        outL.centerAndHalfW = p.biasAndTemporal;
        outL.rightAndHalfH = asfloat(p.frameState);
        outL.upAndRange = p.volumeHalfExtentsAndBeta;
        outL.colorAndFlags = asfloat(p.surfaceCacheInfo);
    }
    return outL;
}

uint activeAreaLightCount(WorldProbeParams wp) {
    // Surface-cache mode leaves wp.romaInfo.z unused (Cornell analytic mode sets surfaceCacheInfo.x == 0).
    return (wp.surfaceCacheInfo.x > 0u) ? min(wp.romaInfo.z, kMaxAreaLights) : 0u;
}

// Smooth finite cutoff from closest point on the rectangle + emitter side gate.
bool evaluateAreaLightRangeAndSide(AreaLightGpu light, float3 worldPos,
                                   out float3 outCardN, out float outSideDot,
                                   out float3 outClosestPt, out float outWRange) {
    float3 center = light.centerAndHalfW.xyz;
    float halfW = light.centerAndHalfW.w;
    float3 right = light.rightAndHalfH.xyz;
    float halfH = light.rightAndHalfH.w;
    float3 up = light.upAndRange.xyz;
    float range = light.upAndRange.w;
    outCardN = cross(right, up);
    float3 toPos = worldPos - center;
    outSideDot = dot(outCardN, toPos);

    uint flags = asuint(light.colorAndFlags.w);
    bool twoSided = (flags & kAreaLightFlagTwoSided) != 0u;
    if (!twoSided && outSideDot <= 1e-4) {
        outClosestPt = center;
        outWRange = 0.0;
        return false;
    }

    float projU = clamp(dot(toPos, right), -halfW, halfW);
    float projV = clamp(dot(toPos, up), -halfH, halfH);
    outClosestPt = center + right * projU + up * projV;
    float distClosest = length(worldPos - outClosestPt);
    if (distClosest >= range || range <= 1e-4) {
        outWRange = 0.0;
        return false;
    }

    float r = distClosest / range;
    float r2 = r * r;
    float w = saturate(1.0 - r2 * r2);
    outWRange = w * w;
    return outWRange > 1e-5;
}

// Exact horizon-clipped 4-vertex rectangle Stokes vector irradiance (integral_Omega cos(theta) d_omega in [0, pi]).
float evaluateAreaLightProjectedSolidAngle(AreaLightGpu light, float3 worldPos, float3 evalN) {
    float3 center = light.centerAndHalfW.xyz;
    float halfW = light.centerAndHalfW.w;
    float3 right = light.rightAndHalfH.xyz;
    float halfH = light.rightAndHalfH.w;
    float3 up = light.upAndRange.xyz;

    float3 inV[4];
    inV[0] = center - right * halfW - up * halfH - worldPos;
    inV[1] = center + right * halfW - up * halfH - worldPos;
    inV[2] = center + right * halfW + up * halfH - worldPos;
    inV[3] = center - right * halfW + up * halfH - worldPos;

    float d[4];
    [unroll]
    for (uint i = 0u; i < 4u; ++i) d[i] = dot(inV[i], evalN);
    if (d[0] <= 0.0 && d[1] <= 0.0 && d[2] <= 0.0 && d[3] <= 0.0) return 0.0;

    // Sutherland-Hodgman clip against receiver horizon dot(v, evalN) >= 0 (max 5 output vertices).
    float3 poly[5];
    uint count = 0u;
    [unroll]
    for (uint i = 0u; i < 4u; ++i) {
        uint j = (i + 1u) & 3u;
        float di = d[i];
        float dj = d[j];
        bool inI = di >= 0.0;
        bool inJ = dj >= 0.0;
        if (inI && count < 5u) poly[count++] = inV[i];
        if (inI != inJ && count < 5u) {
            float t = saturate(di / (di - dj));
            poly[count++] = lerp(inV[i], inV[j], t);
        }
    }
    if (count < 3u) return 0.0;

    float3 vecIrr = float3(0.0);
    for (uint i = 0u; i < count; ++i) {
        float3 a = poly[i];
        float3 b = poly[(i + 1u < count) ? (i + 1u) : 0u];
        float la = length(a);
        float lb = length(b);
        if (la <= 1e-6 || lb <= 1e-6) continue;
        float3 ua = a / la;
        float3 ub = b / lb;
        float3 cr = cross(ua, ub);
        float crLen = length(cr);
        if (crLen > 1e-6) {
            float ang = acos(clamp(dot(ua, ub), -1.0, 1.0));
            vecIrr += (cr / crLen) * ang;
        }
    }
    return 0.5 * abs(dot(vecIrr, evalN));
}

// Analytical direct diffuse irradiance on a surface voxel (light_surfaces.comp.slang).
float3 evaluateAreaLightSurfaceIrradiance(AreaLightGpu light, float3 worldPos, float3 surfN, bool doubleSidedSurf) {
    uint flags = asuint(light.colorAndFlags.w);
    if ((flags & (kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi)) !=
        (kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi)) {
        return float3(0.0);
    }
    float3 cardN;
    float sideDot;
    float3 closestPt;
    float wRange;
    if (!evaluateAreaLightRangeAndSide(light, worldPos, cardN, sideDot, closestPt, wRange)) {
        return float3(0.0);
    }
    float3 evalN = surfN;
    if (doubleSidedSurf && dot(closestPt - worldPos, surfN) < 0.0) evalN = -surfN;
    float projOmega = evaluateAreaLightProjectedSolidAngle(light, worldPos, evalN);
    return light.colorAndFlags.xyz * (projOmega * wRange);
}

#ifdef ATLANTIS_PBR_SURFACE_SLANG
// Direct analytical diffuse (clipped Stokes solid angle) + glossy specular (Karis MRP) in DeferredResolve.
float3 evaluateAreaLightDirectPbr(AreaLightGpu light, PbrSurface surface, float3 worldPos, float3 view,
                                  float alpha, float3 f0, float3 diffuseColor, float3 energyComp) {
    uint flags = asuint(light.colorAndFlags.w);
    if ((flags & kAreaLightFlagAffectDirect) == 0u) return float3(0.0);

    float3 cardN;
    float sideDot;
    float3 closestPt;
    float wRange;
    if (!evaluateAreaLightRangeAndSide(light, worldPos, cardN, sideDot, closestPt, wRange)) {
        return float3(0.0);
    }

    float3 emitRad = light.colorAndFlags.xyz;
    float3 normal = surface.normal;
    float projOmega = evaluateAreaLightProjectedSolidAngle(light, worldPos, normal);
    float3 outRad = (diffuseColor / kRomaPi) * (emitRad * (projOmega * wRange));

    // Karis 2013 Representative Point Method (MRP) clamped to rectangle with solid-angle roughness widening.
    float3 center = light.centerAndHalfW.xyz;
    float halfW = light.centerAndHalfW.w;
    float3 right = light.rightAndHalfH.xyz;
    float halfH = light.rightAndHalfH.w;
    float3 up = light.upAndRange.xyz;
    bool twoSided = (flags & kAreaLightFlagTwoSided) != 0u;
    float3 faceN = (twoSided && sideDot < 0.0) ? -cardN : cardN;

    float3 refl = reflect(-view, normal);
    float denom = dot(refl, faceN);
    float3 repPt = closestPt;
    if (denom < -1e-4) {
        float t = dot(center - worldPos, faceN) / denom;
        if (t > 0.0) {
            float3 hitPt = worldPos + refl * t;
            float3 dHit = hitPt - center;
            float u = clamp(dot(dHit, right), -halfW, halfW);
            float v = clamp(dot(dHit, up), -halfH, halfH);
            repPt = center + right * u + up * v;
        }
    } else {
        // Grazing reflection parallel/away from light plane: choose point on rect maximizing dot(refl, normalize(p-P)).
        float3 hitPt = worldPos + refl * length(closestPt - worldPos);
        float3 dHit = hitPt - center;
        float u = clamp(dot(dHit, right), -halfW, halfW);
        float v = clamp(dot(dHit, up), -halfH, halfH);
        repPt = center + right * u + up * v;
    }

    float3 toRep = repPt - worldPos;
    float dRep = max(length(toRep), 1e-3);
    float3 lRep = toRep / dRep;
    float ndotlRep = max(dot(normal, lRep), 0.0);
    if (ndotlRep > 0.0) {
        float area = 4.0 * halfW * halfH;
        float rEq = sqrt(area / kRomaPi);
        float alphaPrime = clamp(alpha + rEq / max(2.0 * dRep, 1e-3), kMinAlpha, 1.0);
        float cosLight = twoSided ? abs(dot(cardN, -lRep)) : max(dot(cardN, -lRep), 0.0);
        float omega = min((area * max(cosLight, 0.05)) / max(dRep * dRep, 1e-4),
                          4.0 * kRomaPi * alphaPrime * alphaPrime);
        PbrDirectTerms specTerms =
            evaluatePbrDirectSplit(surface, view, lRep, ndotlRep, alphaPrime, f0, float3(0.0), energyComp);
        outRad += specTerms.specular * (emitRad * (omega * wRange * ndotlRep));
    }

    return all(isfinite(outRad)) ? max(outRad, float3(0.0)) : float3(0.0);
}
#endif

#endif

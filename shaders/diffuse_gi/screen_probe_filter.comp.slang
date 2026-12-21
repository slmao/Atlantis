// Spec 0269 / ADR 0306 D2 & Spec 0270 R3: 5x5 edge-stopping joint-bilateral Screen Probe filter + 3x3 firefly clamp.
#include "roma_common.slang"

[[vk::binding(0, 0)]] StructuredBuffer<ScreenProbeParams> screenParamsBuf;
[[vk::binding(1, 0)]] StructuredBuffer<ScreenProbeAnchor> rawAnchors;
[[vk::binding(2, 0)]] RWStructuredBuffer<ScreenProbeAnchor> filteredAnchors;

static float probeLum(float3 rgb) {
    return dot(rgb, float3(0.2126, 0.7152, 0.0722));
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 dispatchId : SV_DispatchThreadID) {
    ScreenProbeParams sp = screenParamsBuf[0];
    uint tilesX = sp.screenAndTiles.z;
    uint tilesY = sp.screenAndTiles.w;
    if (dispatchId.x >= tilesX || dispatchId.y >= tilesY) return;

    uint tileIdx = dispatchId.y * tilesX + dispatchId.x;
    ScreenProbeAnchor center = rawAnchors[tileIdx];
    if ((center.normalAndSurface.y & 0x10000u) == 0u || center.worldPosAndDepth.w <= 0.0 ||
        sp.temporalAndFilter.w >= 0.0) {
        filteredAnchors[tileIdx] = center;
        return;
    }

    float3 centerPos = center.worldPosAndDepth.xyz;
    float centerDepth = center.worldPosAndDepth.w;
    float3 centerN = unpackOctNormal16(center.normalAndSurface.x);
    uint centerMatClass = center.normalAndSurface.y & 0xFFu;
    float4 centerIrrC = unpackHalf4(center.irradianceAndConf);

    float planeTol = max(sp.temporalAndFilter.y, 0.005 * centerDepth);
    float normalCosMin = sp.temporalAndFilter.z;
    int2 tiles = int2(tilesX, tilesY);
    int2 cTile = int2(dispatchId.xy);

    // 1. 3x3 same-plane neighbor statistics for isolated tile firefly clamping.
    bool highRes = (tilesX >= 32u);
    float maxWorldDist = highRes ? 1.6 : 0.85;
    float sigma = highRes ? 0.85 : 0.45;
    float invWorldSigma2 = 1.0 / (sigma * sigma);
    float nbLums[8];
    uint nbCount = 0u;
    float nbLumSum = 0.0;
    for (int dy = -1; dy <= 1; ++dy) {
        for (int dx = -1; dx <= 1; ++dx) {
            if (dx == 0 && dy == 0) continue;
            int2 nt = cTile + int2(dx, dy);
            if (nt.x < 0 || nt.y < 0 || nt.x >= tiles.x || nt.y >= tiles.y) continue;
            ScreenProbeAnchor nb = rawAnchors[uint(nt.y) * tilesX + uint(nt.x)];
            if ((nb.normalAndSurface.y & 0x10000u) == 0u || nb.worldPosAndDepth.w <= 0.0) continue;
            if ((nb.normalAndSurface.y & 0xFFu) != centerMatClass) continue;
            float3 nN = unpackOctNormal16(nb.normalAndSurface.x);
            if (dot(nN, centerN) < normalCosMin) continue;
            float3 diff = nb.worldPosAndDepth.xyz - centerPos;
            if (dot(diff, diff) > maxWorldDist * maxWorldDist) continue;
            if (abs(dot(diff, centerN)) > planeTol || abs(dot(diff, nN)) > planeTol) continue;
            if (abs(nb.worldPosAndDepth.w - centerDepth) / max(centerDepth, 0.1) > 0.10) continue;

            float l = probeLum(unpackHalf4(nb.irradianceAndConf).rgb);
            uint j = nbCount;
            while (j > 0u && nbLums[j - 1u] > l) {
                nbLums[j] = nbLums[j - 1u];
                --j;
            }
            nbLums[j] = l;
            nbLumSum += l;
            ++nbCount;
        }
    }

    float3 clampedCenter = centerIrrC.rgb;
    float nbCap = 1e30;
    if (nbCount >= 2u) {
        float nbMed = nbLums[nbCount >> 1u];
        float nbMean = nbLumSum / float(nbCount);
        nbCap = max(nbMed * 2.25 + 0.12, nbMean * 1.75 + 0.12);
        float cLum = probeLum(clampedCenter);
        if (cLum > nbCap && cLum > 1e-5) {
            clampedCenter *= (nbCap / cLum);
        }
    }
    float clampedCenterLum = probeLum(clampedCenter);
    float neighborClamp = min(nbCap, max(clampedCenterLum * 2.5 + 0.15, 0.25));

    // 2. 5x5 edge-stopping joint-bilateral spatial filter across coplanar nearby tiles.
    float centerW = ((!highRes && sp.rayAndHistory.x >= 16u) ? 3.0 : 1.0) * max(centerIrrC.a, 0.25);
    float3 sumIrr = clampedCenter * centerW;
    float sumW = centerW;
    for (int dy = -2; dy <= 2; ++dy) {
        for (int dx = -2; dx <= 2; ++dx) {
            if (dx == 0 && dy == 0) continue;
            int2 nt = cTile + int2(dx, dy);
            if (nt.x < 0 || nt.y < 0 || nt.x >= tiles.x || nt.y >= tiles.y) continue;
            ScreenProbeAnchor nb = rawAnchors[uint(nt.y) * tilesX + uint(nt.x)];
            if ((nb.normalAndSurface.y & 0x10000u) == 0u || nb.worldPosAndDepth.w <= 0.0) continue;
            if ((nb.normalAndSurface.y & 0xFFu) != centerMatClass) continue;
            float3 nN = unpackOctNormal16(nb.normalAndSurface.x);
            float nDot = dot(nN, centerN);
            if (nDot < normalCosMin) continue;
            float3 diff = nb.worldPosAndDepth.xyz - centerPos;
            float worldDist2 = dot(diff, diff);
            if (worldDist2 > maxWorldDist * maxWorldDist) continue;
            float planeOff = max(abs(dot(diff, centerN)), abs(dot(diff, nN)));
            if (planeOff > planeTol) continue;
            float zRel = abs(nb.worldPosAndDepth.w - centerDepth) / max(centerDepth, 0.1);
            if (zRel > 0.10) continue;

            float4 nIrrC = unpackHalf4(nb.irradianceAndConf);
            float3 nIrr = nIrrC.rgb;
            float nLum = probeLum(nIrr);
            if (nbCount >= 2u && nLum > neighborClamp && nLum > 1e-5) {
                nIrr *= (neighborClamp / nLum);
            }

            float dist2 = float(dx * dx + dy * dy);
            float spatialW = exp((highRes ? -0.14 : -0.25) * dist2) * exp(-worldDist2 * invWorldSigma2);
            float planeW = saturate(1.0 - planeOff / planeTol);
            float normW = saturate((nDot - normalCosMin) / max(1.0 - normalCosMin, 1e-3));
            float w = spatialW * planeW * normW * saturate(nIrrC.a);
            sumIrr += nIrr * w;
            sumW += w;
        }
    }

    float3 outIrr = sumW > 1e-6 ? max(sumIrr / sumW, float3(0.0)) : max(clampedCenter, float3(0.0));
    ScreenProbeAnchor outAnchor = center;
    outAnchor.irradianceAndConf = packHalf4(float4(outIrr, saturate(centerIrrC.a)));
    filteredAnchors[tileIdx] = outAnchor;
}

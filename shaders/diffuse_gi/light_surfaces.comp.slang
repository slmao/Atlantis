// Spec 0265 / ADR 0302 D3: Derivative-free GPU surface-cache relighting (CSM + unculled point lights + optional beta).
#define ATLANTIS_COMPUTE_SHADOW_ONLY 1
#define ATLANTIS_LOCAL_SHADOW_BINDING 2

#include "../deferred_opaque_probe/camera.slang"

[[vk::binding(1, 0)]] Sampler2D<float> shadowMapSampler;

#include "../common/directional_shadow.slang"
#include "../common/local_shadow.slang"
#include "roma_common.slang"
#include "roma_trace.slang"
#include "../common/local_light_area.slang"

[[vk::binding(3, 0)]] StructuredBuffer<WorldProbeParams> paramsBuf;
[[vk::binding(4, 0)]] StructuredBuffer<SurfaceVoxelStatic> surfaceStatic;
[[vk::binding(5, 0)]] StructuredBuffer<WorldProbeSlot> prevSlots;
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> surfaceLitRadiance;
[[vk::binding(7, 0)]] StructuredBuffer<uint> bomWords;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    WorldProbeParams params = paramsBuf[0];
    uint idx = tid.x;
    if (idx >= params.surfaceCacheInfo.x) return;

    SurfaceVoxelStatic st = surfaceStatic[idx];
    uint n = max(params.romaInfo.x, 1u);
    float3 center = params.volumeCenterAndHalf.xyz;
    float3 halfExtents = params.volumeHalfExtentsAndBeta.x > 0.0 ? params.volumeHalfExtentsAndBeta.xyz
                                                                 : float3(params.volumeCenterAndHalf.w);
    uint vx = st.packedVoxelCoord & 0xFFu;
    uint vy = (st.packedVoxelCoord >> 8u) & 0xFFu;
    uint vz = (st.packedVoxelCoord >> 16u) & 0xFFu;
    float3 uvw = (float3(float(vx), float(vy), float(vz)) + 0.5) / float(n);
    float3 worldPos = center - halfExtents + uvw * (2.0 * halfExtents);

    float3 surfN = unpackOctNormal16(st.octNormal);
    float3 albedo = unpackRgb8(st.albedoAndFlags);
    uint flags = (st.albedoAndFlags >> 24u) & 0xFFu;
    bool doubleSided = (flags & 1u) != 0u;
    float3 emissive = unpackRgb9e5(st.emissiveRgb9e5);

    float3 directIrr = float3(0.0);
    // Offset shadow lookups along the surface normal by 0.75 voxel so quantized voxel centers
    // (up to 0.5 voxel behind the triangle plane) never self-shadow in CSM or point-shadow atlases.
    float3 cellSize = (2.0 * halfExtents) / float(n);
    float voxelH = max(dot(abs(surfN), cellSize), 1e-3);

    // 1. Directional sun/fill light with derivative-free 4-cascade CSM shadow.
    if (camera.directionalLightCount > 0u) {
        float3 lightDir = -camera.directionalLights[0].direction;
        float rawDot = dot(surfN, lightDir);
        float ndotl = doubleSided ? abs(rawDot) : max(rawDot, 0.0);
        if (ndotl > 0.0) {
            float3 shadowN = (doubleSided && rawDot < 0.0) ? -surfN : surfN;
            float3 shadowPos = worldPos + shadowN * (0.75 * voxelH);
            float vis = computeShadowFactorNoDeriv(shadowPos, shadowN, ndotl);
            directIrr += camera.directionalLights[0].color * camera.directionalLights[0].intensity * (ndotl * vis);
        }
    }

    // 2. Unculled point/spot lights with squared-distance early-out before sqrt + spot early-out before shadow.
    uint ptCount = min(camera.pointLightCount, 64u);
    for (uint i = 0u; i < ptCount; ++i) {
        PointLightGpu pt = camera.pointLights[i];
        if (pt.intensity <= 0.0 || pt.range <= 1e-4) continue;
        float3 toLight = pt.position - worldPos;
        float distSq = dot(toLight, toLight);
        if (distSq >= pt.range * pt.range) continue;
        float dist = max(sqrt(distSq), 1e-4);
        float3 lDir = toLight / dist;
        float rawDot = dot(surfN, lDir);
        float ndotl = doubleSided ? abs(rawDot) : max(rawDot, 0.0);
        if (ndotl <= 0.0) continue;
        float atten = clamp(1.0 - dist / pt.range, 0.0, 1.0);
        if (camera.spotCones[i].packedCones != 0u) {
            atten *= evaluateSpotAttenuation(camera.spotCones[i], lDir);
            if (atten <= 0.0) continue;
        }
        if (camera._pad1.x != 0u) {
            float3 shadowN = (doubleSided && rawDot < 0.0) ? -surfN : surfN;
            float3 shadowPos = worldPos + shadowN * (0.75 * voxelH);
            atten *= pointShadowVisibility(camera._pad1.x, i, shadowPos - pt.position, shadowN, pt.range, ndotl);
        }
        directIrr += pt.color * (pt.intensity * atten * ndotl);
    }

    // 2b. Analytic rectangular Area Lights (Spec 0342 / Spec 0365 / ADR 0398 D1) with 2-tap stratified BOM-DDA shadows.
    uint areaCount = activeAreaLightCount(params);
    if (areaCount > 0u) {
        uint wpc = max(params.romaInfo.y, 1u);
        float maxCellH = max(max(cellSize.x, cellSize.y), cellSize.z);
        for (uint ai = 0u; ai < areaCount; ++ai) {
            AreaLightGpu areaLight = loadAreaLight(paramsBuf, ai);
            uint aFlags = asuint(areaLight.colorAndFlags.w);
            if ((aFlags & (kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi)) !=
                (kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi)) {
                continue;
            }
            float3 cardN;
            float sideDot;
            float3 closestPt;
            float wRange;
            if (!evaluateAreaLightRangeAndSide(areaLight, worldPos, cardN, sideDot, closestPt, wRange)) continue;
            float3 evalN = surfN;
            if (doubleSided && dot(closestPt - worldPos, surfN) < 0.0) evalN = -surfN;
            float projOmega = evaluateAreaLightProjectedSolidAngle(areaLight, worldPos, evalN);
            if (projOmega <= 1e-5) continue;

            float3 rayOrigin = worldPos + evalN * (1.25 * voxelH);
            float3 lCenter = areaLight.centerAndHalfW.xyz;
            float halfW = areaLight.centerAndHalfW.w;
            float3 lRight = areaLight.rightAndHalfH.xyz;
            float halfH = areaLight.rightAndHalfH.w;
            float3 lUp = areaLight.upAndRange.xyz;
            bool splitU = (halfW >= halfH);
            uint hSeed = (vx * 73856093u) ^ (vy * 19349663u) ^ (vz * 83492791u) ^ (ai * 2654435761u);
            float visSum = 0.0;
            float aboveCnt = 0.0;
            [unroll]
            for (uint s = 0u; s < 2u; ++s) {
                uint sh = hSeed ^ (s * 0x9E3779B9u);
                sh = (sh ^ (sh >> 16u)) * 0x7FEB352Du;
                sh = (sh ^ (sh >> 15u)) * 0x846CA68Bu;
                sh = sh ^ (sh >> 16u);
                float j0 = float(sh & 0xFFFFu) * (1.0 / 65536.0);
                float j1 = float((sh >> 16u) & 0xFFFFu) * (1.0 / 65536.0);
                float u = splitU ? (-1.0 + float(s) + j0) * halfW : (j0 * 2.0 - 1.0) * halfW;
                float v = splitU ? (j1 * 2.0 - 1.0) * halfH : (-1.0 + float(s) + j1) * halfH;
                float3 pCard = lCenter + lRight * u + lUp * v;
                if (dot(pCard - rayOrigin, evalN) <= 1e-4) continue;
                aboveCnt += 1.0;
                visSum += traceAreaLightBomShadow(bomWords, center, halfExtents, n, wpc, rayOrigin, pCard, maxCellH,
                                                  max(n + (n >> 1u), 96u));
            }
            float areaVis = (aboveCnt > 0.5) ? (visSum / aboveCnt) : 1.0;
            directIrr += areaLight.colorAndFlags.xyz * (projOmega * wRange * areaVis);
        }
    }

    // 3. Single-bounce diffuse exitant radiance + energy-conserving WorldPrev multi-bounce beta.
    float3 rad = emissive + (albedo / kRomaPi) * directIrr;
    float beta = saturate(params.volumeHalfExtentsAndBeta.w);
    if (beta > 0.0) {
        WorldProbeParams prevParams = params;
        if ((params.surfaceCacheInfo.w & 2u) != 0u) {
            int3 dCell = decodeProbeScrollShift(params.surfaceCacheInfo.w);
            prevParams.gridOriginAndSpacing.xyz -= float3(dCell) * max(params.gridOriginAndSpacing.w, 1e-4);
        }
        float4 prevIrr = evaluateWorldProbeIrradiance(prevSlots, prevParams, params.romaInfo.w, worldPos, surfN, surfN);
        float3 bounceAlbedo = min(albedo, float3(0.85));
        rad += beta * (bounceAlbedo / kRomaPi) * (prevIrr.rgb * prevIrr.a);
    }

    if (!all(isfinite(rad))) rad = float3(0.0);
    surfaceLitRadiance[idx] = packRgb9e5(max(rad, float3(0.0)));
}

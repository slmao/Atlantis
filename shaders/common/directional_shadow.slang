static const float kShadowBias = 0.0015;

float directionalVisibilityTap(float2 uv, float receiverDepth) {
    return receiverDepth <= shadowMapSampler.SampleLevel(uv, 0.0).r ? 1.0 : 0.0;
}

// Spec 0265 / ADR 0302 D3: derivative-free CSM/single-map visibility for Compute surface relighting.
// Spec 0355 / ADR 0389: multiplies by lockstep drifting cloud shadow (exact 1.0 when disabled).
float computeShadowFactorNoDeriv(float3 worldPosition, float3 surfaceNormal, float ndotl) {
    float cloudVis = 1.0;
    if (camera.directionalLightCount > 0u) {
        cloudVis = evaluateCloudShadowFactor(worldPosition, normalize(-camera.directionalLights[0].direction),
                                             camera.skyAtmosphere);
    }
    float sinTheta = sqrt(max(1.0 - ndotl * ndotl, 0.0));
    if (camera._pad1.y > 1u) {
        float tileSize = camera.shadowCascadeParams.x;
        float invAtlasSize = camera.shadowCascadeParams.y;
        float2 maxTexel = float2(tileSize - 1.0, tileSize - 1.0);
        [unroll]
        for (uint c = 0u; c < 4u; ++c) {
            float texelWorld = camera.shadowCascadeTexelWorldSize[c];
            float depthSpan = camera.shadowCascadeDepthSpan[c];
            float3 biasedPos = worldPosition + surfaceNormal * (texelWorld * (0.45 + 0.55 * sinTheta));
            float4 shadowClip = mul(camera.shadowCascadeViewProjection[c], float4(biasedPos, 1.0));
            float3 ndc = shadowClip.xyz / shadowClip.w;
            if (any(abs(ndc.xy) > 0.995) || ndc.z < 0.0 || ndc.z > 1.0) continue;
            float receiverDepth = ndc.z - (texelWorld * (0.35 + 0.45 * sinTheta)) / max(depthSpan, 0.001);
            float2 localUv = ndc.xy * 0.5 + 0.5;
            float2 tilePxOrigin = float2(float(c & 1u), float(c >> 1u)) * tileSize;
            float2 p = (tilePxOrigin + clamp(floor(localUv * tileSize), float2(0.0, 0.0), maxTexel) + 0.5) * invAtlasSize;
            return directionalVisibilityTap(p, receiverDepth) * cloudVis;
        }
        return cloudVis;
    }
    float3 biasedPos = worldPosition + surfaceNormal * 0.04;
    float4 shadowClip = mul(camera.lightSpaceProjection, mul(camera.lightSpaceView, float4(biasedPos, 1.0)));
    float3 shadowNdc = shadowClip.xyz / shadowClip.w;
    float2 shadowUv = shadowNdc.xy * 0.5 + 0.5;
    if (any(shadowUv < float2(0.0, 0.0)) || any(shadowUv > float2(1.0, 1.0)) || shadowNdc.z < 0.0 || shadowNdc.z > 1.0) {
        return cloudVis;
    }
    return directionalVisibilityTap(shadowUv, shadowNdc.z - kShadowBias * 2.0) * cloudVis;
}

#ifndef ATLANTIS_COMPUTE_SHADOW_ONLY
// HDRP Medium-quality 1D 5x5 Tent PCF weights over 6 texels (Spec 0239 / ADR 0280).
void computeTent5x5Weights(float o, out float w[6]) {
    float s0 = (o + 0.5) * (o + 0.5) * 0.5;
    float a0 = s0 - o;
    float a3 = s0;
    float u1 = 1.0 - o;
    float u2 = 1.0 + o;
    float cl = min(o, 0.0);
    float cr = max(o, 0.0);
    float a1 = u1 - cl * cl;
    float a2 = u2 - cr * cr;
    w[0] = 0.16 * a0;
    w[1] = 0.16 * u1;
    w[2] = 0.16 * (a1 + 1.0);
    w[3] = 0.16 * (a2 + 1.0);
    w[4] = 0.16 * u2;
    w[5] = 0.16 * a3;
}

// Spec 0360 / ADR 0394: rotated Vogel disk offset + IGN rotation for metric PCSS.
float2 pcssVogelOffset(int index, int sampleCount, float rotationRadians) {
    float r = sqrt((float(index) + 0.5) / float(sampleCount));
    float theta = float(index) * 2.39996323 + rotationRadians;
    return float2(cos(theta), sin(theta)) * r;
}

float pcssRotationRadians(float2 screenPixel, float3 worldPosition) {
    float ign = any(screenPixel > float2(0.0, 0.0))
                    ? frac(52.9829189 * frac(dot(screenPixel, float2(0.06711056, 0.00583715))))
                    : frac(sin(dot(worldPosition.xz, float2(12.9898, 78.233)) + worldPosition.y * 37.719) * 43758.5453);
    return ign * 6.2831853;
}

float sampleDirectionalCascade(uint cascadeIndex, float3 worldPosition, float3 surfaceNormal, float ndotl,
                               float3 dWorldDx, float3 dWorldDy, float2 screenPixel, out float3 outNdc) {
    float texelWorld = camera.shadowCascadeTexelWorldSize[cascadeIndex];
    float depthSpan = camera.shadowCascadeDepthSpan[cascadeIndex];
    float sinTheta = sqrt(max(1.0 - ndotl * ndotl, 0.0));
    // ADR 0280 D2: tightened cascade normal/depth bias paired with per-texel geometric RPB.
    float3 biasedPos = worldPosition + surfaceNormal * (texelWorld * (0.20 + 0.35 * sinTheta));
    float4x4 vp = camera.shadowCascadeViewProjection[cascadeIndex];
    float4 shadowClip = mul(vp, float4(biasedPos, 1.0));
    float3 ndc = shadowClip.xyz / shadowClip.w;
    outNdc = ndc;
    if (any(abs(ndc.xy) > 0.995) || ndc.z < 0.0 || ndc.z > 1.0) {
        return -1.0;
    }

    float receiverDepth = ndc.z - (texelWorld * (0.20 + 0.35 * sinTheta)) / max(depthSpan, 0.001);
    float2 localUv = ndc.xy * 0.5 + 0.5;
    float tileSize = camera.shadowCascadeParams.x;
    float invAtlasSize = camera.shadowCascadeParams.y;
    float2 tilePxOrigin = float2(float(cascadeIndex & 1u), float(cascadeIndex >> 1u)) * tileSize;
    float2 maxTexel = float2(tileSize - 1.0, tileSize - 1.0);

    if (camera.directionalLights[0].shadowPcf == 0.0) {
        float2 p = (tilePxOrigin + clamp(floor(localUv * tileSize), float2(0.0, 0.0), maxTexel) + 0.5) * invAtlasSize;
        return directionalVisibilityTap(p, receiverDepth);
    }

    // ADR 0280 D2: geometric receiver-plane depth bias from uniform-flow world derivatives.
    float3 dNdcDx = mul((float3x3)vp, dWorldDx);
    float3 dNdcDy = mul((float3x3)vp, dWorldDy);
    float2 dTexDx = dNdcDx.xy * (0.5 * tileSize);
    float2 dTexDy = dNdcDy.xy * (0.5 * tileSize);
    float det = dTexDx.x * dTexDy.y - dTexDx.y * dTexDy.x;
    float2 rpb = float2(0.0, 0.0);
    if (abs(det) > 1e-6) {
        float invDet = 1.0 / det;
        rpb.x = ( dTexDy.y * dNdcDx.z - dTexDx.y * dNdcDy.z) * invDet;
        rpb.y = (-dTexDy.x * dNdcDx.z + dTexDx.x * dNdcDy.z) * invDet;
        float maxSlope = (2.5 * texelWorld) / max(depthSpan, 0.001);
        rpb = clamp(rpb, float2(-maxSlope, -maxSlope), float2(maxSlope, maxSlope));
        if (!all(isfinite(rpb))) {
            rpb = float2(0.0, 0.0);
        }
    }

    // Spec 0360 / ADR 0394 D2: opt-in metric variable-penumbra PCSS (0.0 keeps exact 5x5 Tent PCF below).
    float pcssLightTan = camera.shadowCascadeParams.z;
    if (pcssLightTan > 0.0) {
        float maxPenumbra = clamp(camera.shadowCascadeParams.w, 1.0, 12.0);
        float searchRadius = clamp((28.0 * pcssLightTan) / max(texelWorld, 1e-4), 1.25, maxPenumbra);
        float2 texelCoord = localUv * tileSize;
        float2 minTileTex = float2(0.5, 0.5);
        float2 maxTileTex = float2(tileSize - 0.5, tileSize - 0.5);
        float rot = pcssRotationRadians(screenPixel, worldPosition);

        float blockerSum = 0.0;
        float blockerCount = 0.0;
        [unroll]
        for (int bi = 0; bi < 8; ++bi) {
            float2 offTex = pcssVogelOffset(bi, 8, rot) * searchRadius;
            float2 sampleTex = clamp(texelCoord + offTex, minTileTex, maxTileTex);
            float mapDepth = shadowMapSampler.SampleLevel((tilePxOrigin + sampleTex) * invAtlasSize, 0.0).r;
            if (mapDepth < receiverDepth + dot(offTex, rpb)) {
                blockerSum += mapDepth;
                blockerCount += 1.0;
            }
        }
        if (blockerCount < 0.5) {
            return 1.0;
        }

        float avgBlocker = blockerSum / blockerCount;
        float blockerDistMeters = max(receiverDepth - avgBlocker, 0.0) * depthSpan;
        float penumbraTexels = clamp((blockerDistMeters * pcssLightTan) / max(texelWorld, 1e-4), 0.75, maxPenumbra);

        float visAcc = 0.0;
        [unroll]
        for (int fi = 0; fi < 16; ++fi) {
            float2 offTex = pcssVogelOffset(fi, 16, rot) * penumbraTexels;
            float2 sampleTex = clamp(texelCoord + offTex, minTileTex, maxTileTex);
            float mapDepth = shadowMapSampler.SampleLevel((tilePxOrigin + sampleTex) * invAtlasSize, 0.0).r;
            visAcc += (receiverDepth + dot(offTex, rpb) <= mapDepth) ? 1.0 : 0.0;
        }
        return visAcc * (1.0 / 16.0);
    }

    // ADR 0280 D1: 5x5 Tent PCF over 6x6 texel footprint via 3x3 tile-clamped GatherRed (9 fetches).
    float2 texelCoord = localUv * tileSize;
    float2 centerTexel = floor(texelCoord);
    float2 offset = texelCoord - centerTexel - 0.5;
    float wx[6];
    float wy[6];
    computeTent5x5Weights(offset.x, wx);
    computeTent5x5Weights(offset.y, wy);

    float2 maxGatherBase = float2(tileSize - 2.0, tileSize - 2.0);
    float acc = 0.0;
    float wsum = 0.0;
    [unroll]
    for (int by = 0; by < 3; ++by) {
        float rawY0 = centerTexel.y + float(by * 2 - 2);
        float ty0 = clamp(rawY0, 0.0, maxGatherBase.y);
        float y0 = clamp(rawY0, 0.0, maxTexel.y);
        float y1 = clamp(rawY0 + 1.0, 0.0, maxTexel.y);
        float oy0 = (y0 + 0.5) - texelCoord.y;
        float oy1 = (y1 + 0.5) - texelCoord.y;
        float wy0 = wy[by * 2];
        float wy1 = wy[by * 2 + 1];
        [unroll]
        for (int bx = 0; bx < 3; ++bx) {
            float rawX0 = centerTexel.x + float(bx * 2 - 2);
            float tx0 = clamp(rawX0, 0.0, maxGatherBase.x);
            float x0 = clamp(rawX0, 0.0, maxTexel.x);
            float x1 = clamp(rawX0 + 1.0, 0.0, maxTexel.x);
            float ox0 = (x0 + 0.5) - texelCoord.x;
            float ox1 = (x1 + 0.5) - texelCoord.x;
            float wx0 = wx[bx * 2];
            float wx1 = wx[bx * 2 + 1];

            // GatherRed at the shared corner of (tx0, ty0)..(tx0+1, ty0+1):
            // w=(0,0), z=(1,0), x=(0,1), y=(1,1) in Vulkan/HLSL top-left UV convention.
            float2 guv = (tilePxOrigin + float2(tx0 + 1.0, ty0 + 1.0)) * invAtlasSize;
            float4 g = shadowMapSampler.GatherRed(guv);
            float d00 = (y0 == ty0) ? ((x0 == tx0) ? g.w : g.z) : ((x0 == tx0) ? g.x : g.y);
            float d10 = (y0 == ty0) ? ((x1 == tx0) ? g.w : g.z) : ((x1 == tx0) ? g.x : g.y);
            float d01 = (y1 == ty0) ? ((x0 == tx0) ? g.w : g.z) : ((x0 == tx0) ? g.x : g.y);
            float d11 = (y1 == ty0) ? ((x1 == tx0) ? g.w : g.z) : ((x1 == tx0) ? g.x : g.y);

            float t00 = (receiverDepth + ox0 * rpb.x + oy0 * rpb.y) <= d00 ? 1.0 : 0.0;
            float t10 = (receiverDepth + ox1 * rpb.x + oy0 * rpb.y) <= d10 ? 1.0 : 0.0;
            float t01 = (receiverDepth + ox0 * rpb.x + oy1 * rpb.y) <= d01 ? 1.0 : 0.0;
            float t11 = (receiverDepth + ox1 * rpb.x + oy1 * rpb.y) <= d11 ? 1.0 : 0.0;

            acc += (wx0 * wy0) * t00 + (wx1 * wy0) * t10 + (wx0 * wy1) * t01 + (wx1 * wy1) * t11;
            wsum += (wx0 + wx1) * (wy0 + wy1);
        }
    }
    return acc / max(wsum, 1e-5);
}

float computeShadowFactor(float3 worldPosition, float3 surfaceNormal, float ndotl,
                          float3 dWorldDx, float3 dWorldDy, float2 screenPixel = float2(0.0, 0.0)) {
    float cloudVis = 1.0;
    if (camera.directionalLightCount > 0u) {
        cloudVis = evaluateCloudShadowFactor(worldPosition, normalize(-camera.directionalLights[0].direction),
                                             camera.skyAtmosphere);
    }
    if (camera._pad1.y > 1u) {
        float vis = -1.0;
        float3 chosenNdc = float3(0.0, 0.0, 0.0);
        uint chosenCascade = 4u;
        [unroll]
        for (uint c = 0u; c < 4u; ++c) {
            if (chosenCascade == 4u) {
                float3 ndc;
                float sampleVis = sampleDirectionalCascade(c, worldPosition, surfaceNormal, ndotl,
                                                           dWorldDx, dWorldDy, screenPixel, ndc);
                if (sampleVis >= 0.0) {
                    vis = sampleVis;
                    chosenNdc = ndc;
                    chosenCascade = c;
                }
            }
        }
        if (chosenCascade == 4u) {
            return cloudVis;
        }
        float edge = max(abs(chosenNdc.x), abs(chosenNdc.y));
        if (chosenCascade < 3u && (edge > 0.90 || chosenNdc.z > 0.97)) {
            float3 nextNdc;
            float nextVis = sampleDirectionalCascade(chosenCascade + 1u, worldPosition, surfaceNormal, ndotl,
                                                     dWorldDx, dWorldDy, screenPixel, nextNdc);
            if (nextVis >= 0.0) {
                float blend = max(saturate((edge - 0.90) / 0.095), saturate((chosenNdc.z - 0.97) / 0.03));
                vis = lerp(vis, nextVis, blend);
            }
        }
        float viewZ = -mul(camera.view, float4(worldPosition, 1.0)).z;
        float maxDist = camera.shadowCascadeSplits.w;
        if (viewZ > maxDist * 0.90) {
            float fade = saturate((viewZ - maxDist * 0.90) / max(maxDist * 0.10, 0.001));
            vis = lerp(vis, 1.0, fade);
        }
        return vis * cloudVis;
    }

    float4 shadowClip = mul(camera.lightSpaceProjection, mul(camera.lightSpaceView, float4(worldPosition, 1.0)));
    float3 shadowNdc = shadowClip.xyz / shadowClip.w;
    float2 shadowUv = shadowNdc.xy * 0.5 + 0.5;
    bool inBounds = all(shadowUv >= float2(0.0, 0.0)) && all(shadowUv <= float2(1.0, 1.0)) &&
                     shadowNdc.z >= 0.0 && shadowNdc.z <= 1.0;
    if (!inBounds) {
        return cloudVis;
    }
    float receiverDepth = shadowNdc.z - kShadowBias;
    if (camera.directionalLights[0].shadowPcf == 0.0) {
        return (receiverDepth <= shadowMapSampler.Sample(shadowUv).r ? 1.0 : 0.0) * cloudVis;
    }

    // ADR 0245: interpolate visibility at texel centers after the individual comparisons.
    const float mapSize = 1024.0;
    const float halfTexel = 0.5 / mapSize;
    float2 f = frac(shadowUv * mapSize - 0.5);
    float v00 = directionalVisibilityTap(shadowUv + float2(-halfTexel, -halfTexel), receiverDepth);
    float v10 = directionalVisibilityTap(shadowUv + float2( halfTexel, -halfTexel), receiverDepth);
    float v01 = directionalVisibilityTap(shadowUv + float2(-halfTexel,  halfTexel), receiverDepth);
    float v11 = directionalVisibilityTap(shadowUv + float2( halfTexel,  halfTexel), receiverDepth);
    return lerp(lerp(v00, v10, f.x), lerp(v01, v11, f.x), f.y) * cloudVis;
}
#endif

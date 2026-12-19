static const float kShadowBias = 0.0015;

float directionalVisibilityTap(float2 uv, float receiverDepth) {
    return receiverDepth <= shadowMapSampler.SampleLevel(uv, 0.0).r ? 1.0 : 0.0;
}

float sampleDirectionalCascade(uint cascadeIndex, float3 worldPosition, float3 surfaceNormal, float ndotl,
                               out float3 outNdc) {
    float texelWorld = camera.shadowCascadeTexelWorldSize[cascadeIndex];
    float depthSpan = camera.shadowCascadeDepthSpan[cascadeIndex];
    float sinTheta = sqrt(max(1.0 - ndotl * ndotl, 0.0));
    float3 biasedPos = worldPosition + surfaceNormal * (texelWorld * (0.75 + 1.25 * sinTheta));
    float4 shadowClip = mul(camera.shadowCascadeViewProjection[cascadeIndex], float4(biasedPos, 1.0));
    float3 ndc = shadowClip.xyz / shadowClip.w;
    outNdc = ndc;
    if (any(abs(ndc.xy) > 0.995) || ndc.z < 0.0 || ndc.z > 1.0) {
        return -1.0;
    }

    float receiverDepth = ndc.z - (texelWorld * (0.35 + 0.65 * sinTheta)) / max(depthSpan, 0.001);
    float2 localUv = ndc.xy * 0.5 + 0.5;
    float tileSize = camera.shadowCascadeParams.x;
    float invAtlasSize = camera.shadowCascadeParams.y;
    float2 tilePxOrigin = float2(float(cascadeIndex & 1u), float(cascadeIndex >> 1u)) * tileSize;
    float2 maxTexel = float2(tileSize - 1.0, tileSize - 1.0);

    if (camera.directionalLights[0].shadowPcf == 0.0) {
        float2 p = (tilePxOrigin + clamp(floor(localUv * tileSize), float2(0.0, 0.0), maxTexel) + 0.5) * invAtlasSize;
        return directionalVisibilityTap(p, receiverDepth);
    }

    // ADR 0245 / ADR 0271: texel-center bilinear PCF clamped strictly inside the cascade's tile.
    float2 texelCoord = localUv * tileSize - 0.5;
    float2 baseTexel = floor(texelCoord);
    float2 f = texelCoord - baseTexel;
    float2 p00 = (tilePxOrigin + clamp(baseTexel + float2(0.0, 0.0), float2(0.0, 0.0), maxTexel) + 0.5) * invAtlasSize;
    float2 p10 = (tilePxOrigin + clamp(baseTexel + float2(1.0, 0.0), float2(0.0, 0.0), maxTexel) + 0.5) * invAtlasSize;
    float2 p01 = (tilePxOrigin + clamp(baseTexel + float2(0.0, 1.0), float2(0.0, 0.0), maxTexel) + 0.5) * invAtlasSize;
    float2 p11 = (tilePxOrigin + clamp(baseTexel + float2(1.0, 1.0), float2(0.0, 0.0), maxTexel) + 0.5) * invAtlasSize;
    float v00 = directionalVisibilityTap(p00, receiverDepth);
    float v10 = directionalVisibilityTap(p10, receiverDepth);
    float v01 = directionalVisibilityTap(p01, receiverDepth);
    float v11 = directionalVisibilityTap(p11, receiverDepth);
    return lerp(lerp(v00, v10, f.x), lerp(v01, v11, f.x), f.y);
}

float computeShadowFactor(float3 worldPosition, float3 surfaceNormal, float ndotl) {
    if (camera._pad1.y > 1u) {
        float vis = -1.0;
        float3 chosenNdc = float3(0.0, 0.0, 0.0);
        uint chosenCascade = 4u;
        [unroll]
        for (uint c = 0u; c < 4u; ++c) {
            if (chosenCascade == 4u) {
                float3 ndc;
                float sampleVis = sampleDirectionalCascade(c, worldPosition, surfaceNormal, ndotl, ndc);
                if (sampleVis >= 0.0) {
                    vis = sampleVis;
                    chosenNdc = ndc;
                    chosenCascade = c;
                }
            }
        }
        if (chosenCascade == 4u) {
            return 1.0;
        }
        float edge = max(abs(chosenNdc.x), abs(chosenNdc.y));
        if (chosenCascade < 3u && (edge > 0.90 || chosenNdc.z > 0.97)) {
            float3 nextNdc;
            float nextVis = sampleDirectionalCascade(chosenCascade + 1u, worldPosition, surfaceNormal, ndotl, nextNdc);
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
        return vis;
    }

    float4 shadowClip = mul(camera.lightSpaceProjection, mul(camera.lightSpaceView, float4(worldPosition, 1.0)));
    float3 shadowNdc = shadowClip.xyz / shadowClip.w;
    float2 shadowUv = shadowNdc.xy * 0.5 + 0.5;
    bool inBounds = all(shadowUv >= float2(0.0, 0.0)) && all(shadowUv <= float2(1.0, 1.0)) &&
                     shadowNdc.z >= 0.0 && shadowNdc.z <= 1.0;
    if (!inBounds) {
        return 1.0;
    }
    float receiverDepth = shadowNdc.z - kShadowBias;
    if (camera.directionalLights[0].shadowPcf == 0.0) {
        return receiverDepth <= shadowMapSampler.Sample(shadowUv).r ? 1.0 : 0.0;
    }

    // ADR 0245: interpolate visibility at texel centers after the individual comparisons.
    const float mapSize = 1024.0;
    const float halfTexel = 0.5 / mapSize;
    float2 f = frac(shadowUv * mapSize - 0.5);
    float v00 = directionalVisibilityTap(shadowUv + float2(-halfTexel, -halfTexel), receiverDepth);
    float v10 = directionalVisibilityTap(shadowUv + float2( halfTexel, -halfTexel), receiverDepth);
    float v01 = directionalVisibilityTap(shadowUv + float2(-halfTexel,  halfTexel), receiverDepth);
    float v11 = directionalVisibilityTap(shadowUv + float2( halfTexel,  halfTexel), receiverDepth);
    return lerp(lerp(v00, v10, f.x), lerp(v01, v11, f.x), f.y);
}

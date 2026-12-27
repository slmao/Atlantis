#if !defined(ATLANTIS_AO_RESOLVE)
#include "../deferred_opaque_probe/camera.slang"
#include "../deferred_opaque_probe/records.slang"

[[vk::binding(1, 0)]]
Sampler2D<float> cameraDepth;
[[vk::binding(2, 0)]]
Sampler2D<float4> shadingImage;
#else
[[vk::binding(0, 0)]]
Sampler2D<float> cameraDepth;
[[vk::binding(1, 0)]]
Sampler2D<float4> rawAoImage;
[[vk::binding(2, 0)]]
Sampler2D<float4> previousHistory;
[[vk::binding(3, 0)]]
Sampler2D<float2> motionVectors;
#endif

struct Constants {
    float4x4 previousClipFromCurrentView;
    float4 projection;
    uint2 extent;
    float2 projectionOffset;
    float worldRadius;
    float intensity;
    float maxRadiusPixels;
    uint frameIndex;
    uint historyValid;
    uint useGbufferNormal;
    uint motionValid;
    uint padding;
};
[[vk::push_constant]]
ConstantBuffer<Constants> constants;

static const float kPi = 3.14159265359;
static const float kHalfPi = 1.57079632679;
static const float kDepthMin = 0.02;
static const float kDepthLogRange = 13.0;

bool inBounds(int2 pixel) {
    return all(pixel >= 0) && all(pixel < int2(constants.extent));
}

float depthLoad(int2 pixel) {
    return cameraDepth.Load(int3(pixel, 0));
}

float viewDistance(float depth) {
    return constants.projection.w / (depth + constants.projection.z);
}

float3 viewPosition(int2 pixel, float depth) {
    float2 ndc = 2.0 * (float2(pixel) + 0.5) / float2(constants.extent) - 1.0;
    float distance = viewDistance(depth);
    return float3((ndc + constants.projectionOffset) * constants.projection.xy, -1.0) * distance;
}

float2 encodeDepth16(float linearZ) {
    float norm = saturate(log2(max(linearZ, kDepthMin) / kDepthMin) / kDepthLogRange);
    float scaled = norm * 255.0;
    float hi = floor(scaled) / 255.0;
    float lo = frac(scaled);
    return float2(hi, lo);
}

float decodeDepth16(float2 packed) {
    float norm = saturate(packed.x + packed.y / 255.0);
    return kDepthMin * exp2(norm * kDepthLogRange);
}

#if !defined(ATLANTIS_AO_RESOLVE)

float3 deltaAt(int2 pixel, float3 center) {
    if (!inBounds(pixel)) return 0.0;
    float depth = depthLoad(pixel);
    return depth < 1.0 ? viewPosition(pixel, depth) - center : 0.0;
}

float3 slope(float3 positive, float3 negative) {
    if (dot(positive, positive) == 0.0) return negative;
    if (dot(negative, negative) == 0.0) return positive;
    return abs(positive.z) < abs(negative.z) ? positive : negative;
}

float3 geometricNormalAt(int2 pixel, float3 center) {
    float3 horizontal = slope(deltaAt(pixel + int2(1, 0), center), -deltaAt(pixel - int2(1, 0), center));
    float3 vertical = slope(deltaAt(pixel + int2(0, 1), center), -deltaAt(pixel - int2(0, 1), center));
    float3 normal = cross(horizontal, vertical);
    float lengthSquared = dot(normal, normal);
    if (lengthSquared < 1e-14) return 0.0;
    return normal * rsqrt(lengthSquared) * (dot(normal, center) > 0.0 ? -1.0 : 1.0);
}

float3 viewNormalAt(int2 pixel, float3 center) {
    if (constants.useGbufferNormal != 0u) {
        float4 shading = shadingImage.Load(int3(pixel, 0));
        float3 worldNormal = decodeOctahedralNormal(shading.xy);
        float3 viewNormal = mul((float3x3)camera.view, worldNormal);
        float lenSq = dot(viewNormal, viewNormal);
        if (isfinite(lenSq) && lenSq > 1e-6) {
            return viewNormal * rsqrt(lenSq);
        }
    }
    return geometricNormalAt(pixel, center);
}

float ign(float2 p) {
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
}

float gtaoIntegrateArc(float h1, float h2, float gamma) {
    float cosGamma = cos(gamma);
    float sinGamma = sin(gamma);
    float a = -cos(2.0 * h1 - gamma) + cosGamma + 2.0 * h1 * sinGamma;
    float b = -cos(2.0 * h2 - gamma) + cosGamma + 2.0 * h2 * sinGamma;
    return 0.25 * (a + b);
}

static const float kSliceRotations[6] = {
    60.0 / 360.0,
    300.0 / 360.0,
    180.0 / 360.0,
    240.0 / 360.0,
    120.0 / 360.0,
    0.0 / 360.0,
};

static const float kTemporalOffsets[4] = {
    0.0,
    0.5,
    0.25,
    0.75,
};

float updateHorizon(float maxH, float candidateH, float distSq, float invRadiusSq) {
    float falloff = saturate(1.0 - distSq * invRadiusSq);
    return candidateH > maxH ? lerp(maxH, candidateH, falloff) : lerp(maxH, candidateH, 0.03);
}

float horizonLoop16(int2 pixel, float3 center, float3 V, float2 rayDir,
                    float rayOffset, float rayStep, float invRadiusSq,
                    int2 minCoord, int2 maxCoord) {
    float maxH = -1.0;
    float t = rayOffset * rayStep + rayStep;
    [unroll]
    for (int step = 0; step < 16; ++step) {
        int2 q = clamp(pixel + int2(floor(t * rayDir)), minCoord, maxCoord);
        if (!all(q == pixel)) {
            float qd = depthLoad(q);
            if (qd >= 1.0) {
                maxH = lerp(maxH, -1.0, 0.03);
            } else {
                float3 delta = viewPosition(q, qd) - center;
                float distSq = dot(delta, delta);
                if (distSq > 1e-6) {
                    float candH = dot(delta, V) * rsqrt(distSq);
                    maxH = updateHorizon(maxH, candH, distSq, invRadiusSq);
                }
            }
        }
        t += rayStep;
    }
    return maxH;
}

float evalSlice(int2 pixel, float3 center, float3 normal, float3 V,
                float phi, float rayOffset, float rayStep, float invRadiusSq,
                int2 minCoord, int2 maxCoord) {
    float2 omega = float2(cos(phi), sin(phi));
    float3 dirVec = normalize(float3(omega.x * sign(constants.projection.x),
                                     omega.y * sign(constants.projection.y), 0.0));
    float3 orthoDir = dirVec - V * dot(dirVec, V);
    float orthoLen = length(orthoDir);
    if (orthoLen < 1e-5) return 1.0;
    orthoDir /= orthoLen;
    float3 sliceNormal = normalize(cross(orthoDir, V));
    float3 projNormal = normal - sliceNormal * dot(normal, sliceNormal);
    float projLen = length(projNormal);
    if (projLen < 1e-5) return 1.0;
    float cosGamma = clamp(dot(projNormal, V) / projLen, -1.0, 1.0);
    float gammaSign = dot(projNormal, orthoDir) >= 0.0 ? 1.0 : -1.0;
    float gamma = gammaSign * acos(cosGamma);

    float cosHPos = horizonLoop16(pixel, center, V,  omega, rayOffset, rayStep, invRadiusSq, minCoord, maxCoord);
    float cosHNeg = horizonLoop16(pixel, center, V, -omega, rayOffset, rayStep, invRadiusSq, minCoord, maxCoord);

    float h1 = clamp(-acos(clamp(cosHNeg, -1.0, 1.0)), gamma - kHalfPi, gamma + kHalfPi);
    float h2 = clamp( acos(clamp(cosHPos, -1.0, 1.0)), gamma - kHalfPi, gamma + kHalfPi);
    float arc = gtaoIntegrateArc(h1, h2, gamma);
    return isfinite(arc) ? saturate(arc) : 1.0;
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int2 pixel = int2(position.xy);
    if (!inBounds(pixel)) return float4(1.0, 0.0, 0.0, 0.0);
    float depth = depthLoad(pixel);
    if (depth >= 1.0) return float4(1.0, 0.0, 0.0, 0.0);
    float3 center = viewPosition(pixel, depth);
    float3 normal = viewNormalAt(pixel, center);
    if (dot(normal, normal) < 0.25) return float4(1.0, 0.0, 0.0, 0.0);
    float3 V = normalize(-center);

    float worldRadius = constants.worldRadius;
    float invRadiusSq = 1.0 / (worldRadius * worldRadius);
    float fovCorr = float(constants.extent.y) / max(abs(constants.projection.y), 1e-5) * 0.25;
    float scaleFactor = (float(constants.extent.x) * float(constants.extent.y)) / (960.0 * 540.0);
    float radInPx = max(16.0, constants.maxRadiusPixels * sqrt(scaleFactor));
    float radSS = clamp(worldRadius * fovCorr / max(-center.z, 0.05), 16.0, radInPx);
    float rayStep = max(1.0, radSS / 17.0);

    int2 maxCoord = max(int2(0, 0), int2(constants.extent) - int2(2, 2));
    int2 minCoord = min(int2(2, 2), maxCoord);

    float baseNoise = ign(float2(pixel));
    float spatialOffset = 0.25 * float((pixel.y - pixel.x) & 3);

    float vis = 1.0;
    if (constants.historyValid != 0u) {
        float rot = kSliceRotations[constants.frameIndex % 6u];
        float tOff = kTemporalOffsets[(constants.frameIndex / 6u) % 4u];
        float rayOffset = frac(spatialOffset + tOff);
        float phi = (baseNoise + rot) * kPi;
        vis = evalSlice(pixel, center, normal, V, phi, rayOffset, rayStep, invRadiusSq, minCoord, maxCoord);
    } else {
        float visSum = 0.0;
        [unroll]
        for (int s = 0; s < 4; ++s) {
            float phi = (baseNoise + kSliceRotations[s]) * kPi;
            visSum += evalSlice(pixel, center, normal, V, phi, spatialOffset, rayStep, invRadiusSq, minCoord, maxCoord);
        }
        vis = saturate(visSum * 0.25);
    }

    float2 packedZ = encodeDepth16(-center.z);
    return float4(vis, packedZ.x, packedZ.y, 1.0);
}

#else

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int2 pixel = int2(position.xy);
    if (!inBounds(pixel)) return float4(1.0, 1.0, 0.0, 0.0);
    float depth = depthLoad(pixel);
    if (depth >= 1.0) return float4(1.0, 1.0, 0.0, 0.0);

    float centerZ = viewDistance(depth);
    int2 maxPixel = int2(constants.extent) - int2(1, 1);

    // HDRP 4x4 depth-bilateral spatial denoise (aggressiveness = 0.15 * 15.0 = 2.25).
    float total = 0.0;
    float totalWeight = 0.0;
    float minNb = 1.0;
    float maxNb = 0.0;
    float sumNb = 0.0;
    float cntNb = 0.0;

    [unroll]
    for (int dy = -1; dy <= 2; ++dy) {
        [unroll]
        for (int dx = -1; dx <= 2; ++dx) {
            int2 q = clamp(pixel + int2(dx, dy), int2(0, 0), maxPixel);
            float4 raw = rawAoImage.Load(int3(q, 0));
            if (raw.a < 0.5) continue;
            float qDepth = depthLoad(q);
            if (qDepth >= 1.0) continue;
            float qZ = viewDistance(qDepth);
            float w = (dx == 0 && dy == 0) ? 1.0 : saturate(1.0 - (2.25 * abs(qZ - centerZ) + 0.01));
            total += w * raw.r;
            totalWeight += w;
            if (dx >= -1 && dx <= 1 && dy >= -1 && dy <= 1 && w > 0.1) {
                minNb = min(minNb, raw.r);
                maxNb = max(maxNb, raw.r);
                sumNb += raw.r;
                cntNb += 1.0;
            }
        }
    }

    float currVis = totalWeight > 1e-5 ? saturate(total / totalWeight) : 1.0;
    float finalVis = currVis;

    if (constants.historyValid != 0u) {
        float2 invExtent = 1.0 / float2(constants.extent);
        float2 uv = (float2(pixel) + 0.5) * invExtent;
        float2 halfTexel = 0.5 * invExtent;
        float2 rasterUv = uv - 0.5 * constants.projectionOffset;
        float2 ndc = rasterUv * 2.0 - 1.0;
        float3 viewPos = float3((ndc + constants.projectionOffset) * constants.projection.xy, -1.0) * centerZ;
        float4 prevClip = mul(constants.previousClipFromCurrentView, float4(viewPos, 1.0));
        bool camValid = all(isfinite(prevClip)) && prevClip.w > 0.0 && prevClip.z >= 0.0 && prevClip.z < prevClip.w;
        float2 camUv = camValid ? ((prevClip.xy / prevClip.w) * 0.5 + 0.5) : uv;
        bool isDynamic = false;
        float2 dynMv = float2(0.0, 0.0);
        if (constants.motionValid != 0u) {
            float2 sampledMv = motionVectors.Load(int3(pixel, 0));
            if (isfinite(sampledMv.x) && isfinite(sampledMv.y) && sampledMv.x > -2.5) {
                isDynamic = true;
                dynMv = sampledMv;
            }
        }
        if (isDynamic || camValid) {
            float2 historyUv = isDynamic ? (uv - dynMv) : camUv;
            if (all(historyUv >= halfTexel) && all(historyUv <= 1.0 - halfTexel)) {
                float2 nearestUv = (floor(historyUv * float2(constants.extent)) + 0.5) * invExtent;
                float prevVis = previousHistory.SampleLevel(historyUv, 0).g;
                float4 prevNear = previousHistory.SampleLevel(nearestUv, 0);
                float prevZ = decodeDepth16(prevNear.ba);

                float refZ = isDynamic ? centerZ : prevClip.w;
                float relZDiff = abs(prevZ - refZ) / max(refZ, 0.1);
                float depthSim = saturate(1.0 - relZDiff / (isDynamic ? 0.16 : 0.05));

                float mvPx = length((historyUv - uv) * float2(constants.extent));
                float objMvPx = isDynamic ? length((dynMv - (uv - camUv)) * float2(constants.extent)) : 0.0;
                float motionWeight = saturate(max(mvPx, objMvPx * 1.5) * 0.05);

                float avgNb = cntNb > 0.0 ? sumNb / cntNb : currVis;
                float nudge = lerp(2.625, 0.25, motionWeight) * abs(avgNb - currVis);
                float lo = saturate(min(minNb, currVis) - nudge);
                float hi = saturate(max(maxNb, currVis) + nudge);
                float clampedPrev = clamp(prevVis, lo, hi);

                float diff = abs(currVis - clampedPrev) / max(max(clampedPrev, currVis), 0.1);
                float w = saturate(1.0 - diff);
                float feedback = lerp(0.85, 0.95, w * w);
                finalVis = lerp(currVis, clampedPrev, feedback * depthSim * (1.0 - 0.5 * motionWeight));
            }
        }
    }

    float outVis = finalVis > 0.0 ? pow(finalVis, constants.intensity) : 0.0;
    float2 packedZ = encodeDepth16(centerZ);
    return float4(outVis, saturate(finalVis), packedZ.x, packedZ.y);
}

#endif

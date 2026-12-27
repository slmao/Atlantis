struct VertexInput { [[vk::location(0)]] float2 position; };

[shader("vertex")]
float4 vertexMain(VertexInput input) : SV_Position {
    return float4(input.position, 0.0, 1.0);
}

[[vk::binding(0, 0)]] Sampler2D<float4> currentColor;
[[vk::binding(1, 0)]] Sampler2D<float> currentDepth;
[[vk::binding(2, 0)]] Sampler2D<float4> previousHistory;
[[vk::binding(3, 0)]] Sampler2D<float2> motionVectors;

struct Constants {
    float4x4 previousClipFromCurrentView;
    float4 projection;
    float2 projectionOffset;
    float2 inverseExtent;
    uint historyValid;
    float exposureScale;
    uint motionValid;
    uint padding;
};
[[vk::push_constant]] ConstantBuffer<Constants> config;

static const float invalidDepth = -65504.0;
static const float kClampMax = 65472.0;

float3 toYCoCg(float3 c) {
    return float3((c.r + 2.0 * c.g + c.b) * 0.25, (c.r - c.b) * 0.5, (-c.r + 2.0 * c.g - c.b) * 0.25);
}

float3 toRgb(float3 c) {
    return float3(c.x + c.y - c.z, c.x + c.z, c.x - c.y - c.z);
}

// Spec 0234 / ADR 0275 D2: exposure-normalized Karis/Reinhard perceptual space.
// History stays scene-linear; scaling the perceptual knee by exposureScale is algebraically identical
// to pre-exposing before Karis compression and un-exposing after inversion.
float perceptualWeight(float3 ycocg, float exposureScale) {
    return rcp(max(ycocg.x, 0.0) * exposureScale + 1.0);
}

float perceptualInvWeight(float3 ycocg, float exposureScale) {
    return rcp(max(1.0 - ycocg.x * exposureScale, 1e-4));
}

// Playdead ray-to-AABB clip toward box center.
float3 directClipToAabb(float3 history, float3 minimum, float3 maximum) {
    float3 center = 0.5 * (maximum + minimum);
    float3 extents = max(0.5 * (maximum - minimum), float3(1e-6));
    float3 offset = history - center;
    float3 absUnit = abs(offset / extents);
    float maxUnit = max(absUnit.x, max(absUnit.y, absUnit.z));
    if (maxUnit > 1.0) return center + (offset / maxUnit);
    return history;
}

// Jimenez 2016 / HDRP 5-tap Catmull-Rom bicubic history sampling with 5-tap anti-ringing clamp.
float3 sampleHistoryBicubic5Tap(float2 uv, float2 invExtent, float2 halfTexel, float sharpening) {
    float2 texSize = 1.0 / invExtent;
    float2 samplePos = uv * texSize;
    float2 tc1 = floor(samplePos - 0.5) + 0.5;
    float2 f = samplePos - tc1;
    float2 f2 = f * f;
    float2 f3 = f * f2;

    float c = sharpening;
    float2 w0 = -c         * f3 + 2.0 * c         * f2 - c * f;
    float2 w1 =  (2.0 - c) * f3 - (3.0 - c)       * f2 + 1.0;
    float2 w2 = -(2.0 - c) * f3 + (3.0 - 2.0 * c) * f2 + c * f;
    float2 w3 =  c         * f3 - c               * f2;

    float2 w12 = w1 + w2;
    float2 tc0  = invExtent * (tc1 - 1.0);
    float2 tc3  = invExtent * (tc1 + 2.0);
    float2 tc12 = invExtent * (tc1 + w2 / max(w12, float2(1e-5)));

    float3 s0 = previousHistory.SampleLevel(clamp(float2(tc12.x, tc0.y),  halfTexel, 1.0 - halfTexel), 0).rgb;
    float3 s1 = previousHistory.SampleLevel(clamp(float2(tc0.x,  tc12.y), halfTexel, 1.0 - halfTexel), 0).rgb;
    float3 s2 = previousHistory.SampleLevel(clamp(float2(tc12.x, tc12.y), halfTexel, 1.0 - halfTexel), 0).rgb;
    float3 s3 = previousHistory.SampleLevel(clamp(float2(tc3.x,  tc12.y), halfTexel, 1.0 - halfTexel), 0).rgb;
    float3 s4 = previousHistory.SampleLevel(clamp(float2(tc12.x, tc3.y),  halfTexel, 1.0 - halfTexel), 0).rgb;

    float cw0 = w12.x * w0.y;
    float cw1 = w0.x  * w12.y;
    float cw2 = w12.x * w12.y;
    float cw3 = w3.x  * w12.y;
    float cw4 = w12.x * w3.y;

    float3 filtered = (s0 * cw0 + s1 * cw1 + s2 * cw2 + s3 * cw3 + s4 * cw4) * rcp(cw0 + cw1 + cw2 + cw3 + cw4);
    float3 lo = min(min(s0, s1), min(s2, min(s3, s4)));
    float3 hi = max(max(s0, s1), max(s2, max(s3, s4)));
    return clamp(filtered, max(lo, 0.0), min(hi, kClampMax));
}

[shader("fragment")]
float4 fragmentMain(float4 pixel : SV_Position) : SV_Target {
    float2 uv = pixel.xy * config.inverseExtent;
    float3 color = clamp(currentColor.SampleLevel(uv, 0).rgb, 0.0, kClampMax);
    float2 halfTexel = 0.5 * config.inverseExtent;

    // Spec 0234 / ADR 0275 D3: dilate nearest depth across the 5-tap '+' cross before sky bypass
    // so 1-pixel geometry silhouettes against sky antialias cleanly while open sky stays passthrough.
    float depth = currentDepth.SampleLevel(uv, 0);
    [unroll] for (int axis = 0; axis < 2; ++axis) {
        float2 offset = (axis == 0 ? float2(1, 0) : float2(0, 1)) * config.inverseExtent;
        depth = min(depth, currentDepth.SampleLevel(clamp(uv - offset, halfTexel, 1.0 - halfTexel), 0));
        depth = min(depth, currentDepth.SampleLevel(clamp(uv + offset, halfTexel, 1.0 - halfTexel), 0));
    }
    if (depth >= 1.0) return float4(color, invalidDepth);

    float distance = config.projection.w / (depth + config.projection.z);
    if (!isfinite(distance) || distance <= 0.0) return float4(color, invalidDepth);
    float encodedDepth = log2(distance);
    if (config.historyValid == 0) return float4(color, encodedDepth);

    // History pixels live on the unjittered grid. Project the current grid point into the jittered depth image.
    // All 8 Halton (2,3) phases stay within +/-0.43 px (< 0.5 px), keeping lookup on the current raster texel.
    bool isDynamic = false;
    float2 dynMv = float2(0.0, 0.0);
    if (config.motionValid != 0u) {
        // Spec 0332 R4: 3x3 closest-depth velocity dilation so moving silhouettes keep sharp foreground motion.
        float bestD = 1.0;
        float2 bestUv = uv;
        [unroll] for (int dy = -1; dy <= 1; ++dy) {
            [unroll] for (int dx = -1; dx <= 1; ++dx) {
                float2 tap = clamp(uv + float2(dx, dy) * config.inverseExtent, halfTexel, 1.0 - halfTexel);
                float td = currentDepth.SampleLevel(tap, 0);
                if (td < bestD) {
                    bestD = td;
                    bestUv = tap;
                }
            }
        }
        float2 sampledMv = motionVectors.SampleLevel(bestUv, 0).xy;
        if (isfinite(sampledMv.x) && isfinite(sampledMv.y) && sampledMv.x > -2.5) {
            isDynamic = true;
            dynMv = sampledMv;
        }
    }

    float2 historyUv;
    float motion;
    if (isDynamic) {
        historyUv = uv - dynMv;
        if (any(historyUv < halfTexel) || any(historyUv > 1.0 - halfTexel)) return float4(color, encodedDepth);
        float2 nearestUv = (floor(historyUv / config.inverseExtent) + 0.5) * config.inverseExtent;
        float historyDepth = previousHistory.SampleLevel(nearestUv, 0).a;
        motion = length(dynMv / config.inverseExtent);
        if (!isfinite(historyDepth) || historyDepth == invalidDepth || abs(historyDepth - encodedDepth) > 0.35)
            return float4(color, encodedDepth);
    } else {
        float2 rasterUv = uv - 0.5 * config.projectionOffset;
        float2 ndc = rasterUv * 2.0 - 1.0;
        float3 viewPosition = float3((ndc + config.projectionOffset) * config.projection.xy, -1.0) * distance;
        float4 previous = mul(config.previousClipFromCurrentView, float4(viewPosition, 1.0));
        if (!all(isfinite(previous)) || previous.w <= 0.0 || previous.z < 0.0 || previous.z >= previous.w)
            return float4(color, encodedDepth);
        historyUv = (previous.xy / previous.w) * 0.5 + 0.5;
        if (any(historyUv < halfTexel) || any(historyUv > 1.0 - halfTexel)) return float4(color, encodedDepth);
        float2 nearestUv = (floor(historyUv / config.inverseExtent) + 0.5) * config.inverseExtent;
        float historyDepth = previousHistory.SampleLevel(nearestUv, 0).a;
        float expectedDepth = log2(previous.w);
        motion = length((historyUv - uv) / config.inverseExtent);
        const bool differentDepth = abs(historyDepth - expectedDepth) > 0.032 + 0.001 * abs(expectedDepth);
        // Reject stale foreground history on newly uncovered static background even under a stationary camera.
        const bool foregroundDeparted = (config.motionValid != 0u) && (historyDepth < encodedDepth - 0.08);
        if (!isfinite(historyDepth) || historyDepth == invalidDepth || (differentDepth && motion > 0.8) ||
            foregroundDeparted)
            return float4(color, encodedDepth);
    }

    float3 histRgb = sampleHistoryBicubic5Tap(historyUv, config.inverseExtent, halfTexel, 0.35);
    if (!all(isfinite(histRgb))) return float4(color, encodedDepth);

    float exposureScale = clamp(config.exposureScale, 1e-4, 1e6);
    float3 history = toYCoCg(histRgb);
    history *= perceptualWeight(history, exposureScale);

    float3 center = toYCoCg(color);
    center *= perceptualWeight(center, exposureScale);

    // 3x3 neighborhood moments in exposure-normalized perceptual YCoCg space.
    float3 m1 = center;
    float3 m2 = center * center;
    [unroll] for (int y = -1; y <= 1; ++y) {
        [unroll] for (int x = -1; x <= 1; ++x) {
            if (x == 0 && y == 0) continue;
            float2 tap = clamp(uv + float2(x, y) * config.inverseExtent, halfTexel, 1.0 - halfTexel);
            float3 n = toYCoCg(clamp(currentColor.SampleLevel(tap, 0).rgb, 0.0, kClampMax));
            n *= perceptualWeight(n, exposureScale);
            m1 += n;
            m2 += n * n;
        }
    }
    m1 *= (1.0 / 9.0);
    m2 *= (1.0 / 9.0);
    float3 stdDev = sqrt(max(m2 - m1 * m1, float3(0.0)));

    // Temporal-contrast anti-flicker (HDRP MEDIUM_QUALITY: antiFlicker=0.5 -> localized=1.75, contrastMax=0.7).
    float histLumaE = history.x * exposureScale;
    float centLumaE = center.x * exposureScale;
    float m1LumaE = m1.x * exposureScale;
    float stdLumaE = stdDev.x * exposureScale;
    float aggClamped = clamp(histLumaE, m1LumaE - stdLumaE * 0.5, m1LumaE + stdLumaE * 0.5);
    float temporalContrast = saturate(abs(centLumaE - aggClamped) / max(0.15, max(centLumaE, aggClamped)));
    float stDevMult = 1.5 + lerp(0.0, 1.75, smoothstep(0.05, 0.7, temporalContrast));
    stDevMult = lerp(stDevMult, 0.75, saturate(motion / 50.0));

    float3 boxMin = m1 - stdDev * stDevMult;
    float3 boxMax = m1 + stdDev * stDevMult;
    float3 clipped = directClipToAabb(history, boxMin, boxMax);

    // HistoryContrast blend modulation at rest, ramped up under camera motion.
    float baseBlend = 0.125;
    float lumaContrast = max((boxMax.x - boxMin.x) * exposureScale, 0.0) / max(aggClamped, 1e-4);
    float contrastBlend = saturate(baseBlend * rcp(1.0 + lumaContrast));
    float blendFactor = lerp(baseBlend, contrastBlend, 0.35);
    blendFactor = lerp(blendFactor, saturate(2.0 * blendFactor), saturate(motion / 50.0));
    blendFactor = clamp(blendFactor, 0.03, 0.98);

    float3 resolved = lerp(clipped, center, blendFactor);
    resolved *= perceptualInvWeight(resolved, exposureScale);
    float3 outRgb = clamp(toRgb(resolved), 0.0, kClampMax);
    if (!all(isfinite(outRgb))) outRgb = color;
    return float4(outRgb, encodedDepth);
}

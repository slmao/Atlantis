#include "ssgi_common.slang"

#ifdef ATLANTIS_DEFERRED_SSGI
#include "ssgi_deferred_inputs.slang"
#else
[[vk::binding(0, 0)]] Sampler2D<float> sceneDepth;
[[vk::binding(1, 0)]] Sampler2D<float4> sceneColor;
[[vk::binding(2, 0)]] Sampler2D<float4> diffuseRecord;
#endif

float depthAt(int2 pixel) {
    return sceneDepth.Load(int3(pixel, 0));
}

#ifndef ATLANTIS_DEFERRED_SSGI
float3 deltaAt(int2 pixel, float3 center) {
    if (!inExtent(pixel, settings.extent)) return 0.0;
    float d = depthAt(pixel);
    return d < 1.0 ? viewPosition(pixel, viewDepth(d)) - center : 0.0;
}

float3 normalAt(int2 pixel, float3 center) {
    return facingNormal(center,
        nearerSlope(deltaAt(pixel + int2(1, 0), center), -deltaAt(pixel - int2(1, 0), center)),
        nearerSlope(deltaAt(pixel + int2(0, 1), center), -deltaAt(pixel - int2(0, 1), center)));
}
#endif

float ign(float2 p) {
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
}

float edgeConfidence(float2 uv) {
    float2 margin = min(uv, 1.0 - uv);
    return smoothstep(0.002, 0.04, min(margin.x, margin.y));
}

// 2D screen-space perspective-correct ray march with 2-step binary refinement (ADR 0255 D3).
float4 traceScreenRay(int2 receiver, float3 center, float3 viewNormal, float3 dir,
                      float maxDonorLum, float stepJitter) {
    const float maxDist = 16.0;
    const int kSteps = 20;
    float3 P0 = center + viewNormal * max(0.025, -center.z * 0.004);
    if (P0.z >= -0.06) return 0.0;

    float rayLen = maxDist;
    if (dir.z > 1e-4) {
        float tNear = (-0.08 - P0.z) / dir.z;
        if (tNear <= 0.03) return 0.0;
        rayLen = min(rayLen, tNear);
    }
    float3 P1 = P0 + dir * rayLen;
    float2 uv0 = projectToUv(P0);
    float2 uv1 = projectToUv(P1);
    float2 duv = uv1 - uv0;
    float duvLen = length(duv);
    if (duvLen < 1e-5) return 0.0;

    float tClip = min(1.0, 0.55 / duvLen);
    if (abs(duv.x) > 1e-6) {
        float tx = duv.x > 0.0 ? (0.999 - uv0.x) / duv.x : (0.001 - uv0.x) / duv.x;
        tClip = min(tClip, max(tx, 0.0));
    }
    if (abs(duv.y) > 1e-6) {
        float ty = duv.y > 0.0 ? (0.999 - uv0.y) / duv.y : (0.001 - uv0.y) / duv.y;
        tClip = min(tClip, max(ty, 0.0));
    }
    if (tClip <= 0.002) return 0.0;

    float invZ0 = 1.0 / (-P0.z);
    float invZ1 = 1.0 / (-P1.z);
    float2 uvEnd = uv0 + duv * tClip;
    float invZEnd = lerp(invZ0, invZ1, tClip);

    float prevS = 0.0;
    bool prevBehind = false;
    float prevSceneZ = -P0.z;
    int2 lastPixel = receiver;

    [loop]
    for (int step = 1; step <= kSteps; ++step) {
        float u = (float(step) - 0.5 + 0.5 * stepJitter) / float(kSteps);
        float s = pow(u, 1.6);
        float2 uv = lerp(uv0, uvEnd, s);
        int2 pixel = int2(uv * float2(settings.extent));
        if (!inExtent(pixel, settings.extent) || all(pixel == lastPixel)) {
            prevS = s;
            continue;
        }
        lastPixel = pixel;
        float d = depthAt(pixel);
        if (d >= 1.0) {
            prevBehind = false;
            prevS = s;
            continue;
        }
        float sceneZ = viewDepth(d);
        float rayZ = 1.0 / max(lerp(invZ0, invZEnd, s), 1e-6);
        float gap = rayZ - sceneZ;

        if (gap < 0.0) {
            prevBehind = false;
            prevSceneZ = sceneZ;
            prevS = s;
            continue;
        }

        float prevRayZ = 1.0 / max(lerp(invZ0, invZEnd, prevS), 1e-6);
        float dzStep = abs(rayZ - prevRayZ);
        float thickness = clamp(max(0.12, max(dzStep * 1.4, sceneZ * 0.055)), 0.12, 1.8);

        // Reset foreground lock when stepping onto a deeper background surface layer.
        if (prevBehind && sceneZ > prevSceneZ + thickness) {
            prevBehind = false;
        }
        if (gap > thickness || prevBehind) {
            prevBehind = true;
            prevSceneZ = sceneZ;
            prevS = s;
            continue;
        }

        float lo = prevS;
        float hi = s;
        int2 hitPixel = pixel;
        float hitSceneZ = sceneZ;
        float2 hitUv = uv;
        [unroll]
        for (int b = 0; b < 2; ++b) {
            float mid = 0.5 * (lo + hi);
            float2 mUv = lerp(uv0, uvEnd, mid);
            int2 mPx = int2(mUv * float2(settings.extent));
            if (inExtent(mPx, settings.extent)) {
                float md = depthAt(mPx);
                if (md < 1.0) {
                    float mSceneZ = viewDepth(md);
                    float mRayZ = 1.0 / max(lerp(invZ0, invZEnd, mid), 1e-6);
                    float mGap = mRayZ - mSceneZ;
                    if (mGap >= 0.0 && mGap <= thickness) {
                        hi = mid;
                        hitPixel = mPx;
                        hitSceneZ = mSceneZ;
                        hitUv = mUv;
                    } else {
                        lo = mid;
                    }
                } else {
                    lo = mid;
                }
            }
        }

        float3 donorPos = viewPosition(hitPixel, hitSceneZ);
        float3 sep = donorPos - center;
        float hitDist = length(sep);
        if (hitDist < 0.04 || hitDist > maxDist * 1.1) break;
        float3 incoming = sep / hitDist;
        float recFacing = dot(incoming, viewNormal);
        if (recFacing <= 0.02) break;

        float distFade = 1.0 - smoothstep(maxDist * 0.72, maxDist, hitDist);
        float conf = edgeConfidence(hitUv) * distFade;

#ifdef ATLANTIS_DEFERRED_SSGI
        float donorClass = scenePayload.Load(int3(hitPixel, 0)).a;
        if (donorClass == 0.0) break;
        float4 donorShading = sceneShading.Load(int3(hitPixel, 0));
        float3 donorWorldN = decodeOctahedralNormal(donorShading.xy);
        float3 donorViewN = normalize(mul((float3x3)camera.view, donorWorldN));
        if (!all(isfinite(donorViewN)) || dot(donorViewN, donorViewN) < 0.5) break;
        float diffuseBounceScale = 1.0 - donorShading.w * (1.0 - donorShading.z) * 0.75;
#else
        float donorRecA = diffuseRecord.Load(int3(hitPixel, 0)).a;
        if (donorRecA == 0.0) break;
        float3 donorViewN = normalAt(hitPixel, donorPos);
        if (dot(donorViewN, donorViewN) < 0.5) break;
        float diffuseBounceScale = donorRecA > 0.0 ? 1.0 : 0.25;
#endif

        float donorFacing = dot(-incoming, donorViewN);
        if (donorFacing <= 0.02) {
            // Backface of solid geometry blocks the sky instead of leaking sky SH.
            return float4(0.0, 0.0, 0.0, conf * 0.85);
        }

        float3 color = max(sceneColor.Load(int3(hitPixel, 0)).rgb, 0.0);
        if (!all(isfinite(color))) return float4(0.0, 0.0, 0.0, conf * 0.5);
        color *= diffuseBounceScale;
        float lum = luminance(color);
        if (lum > maxDonorLum) {
            color *= maxDonorLum / max(lum, 1e-6);
        }
        return float4(color * conf, conf);
    }
    return 0.0;
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    int2 halfPixel = int2(position.xy);
    int2 pixel = min(halfPixel * 2 + 1, int2(settings.extent) - 1);
    float d = depthAt(pixel);
    if (d >= 1.0) return 0.0;
#ifdef ATLANTIS_DEFERRED_SSGI
    if (deferredReceiverDepth(pixel) == 0.0) return 0.0;
#else
    float4 recInfo = diffuseRecord.Load(int3(pixel, 0));
    if (recInfo.a == 0.0) return 0.0;
#endif
    float dist = viewDepth(d);
    if (!isfinite(dist) || dist <= 0.0) return 0.0;

    float3 center = viewPosition(pixel, dist);
#ifdef ATLANTIS_DEFERRED_SSGI
    float4 shading = sceneShading.Load(int3(pixel, 0));
    float3 worldN = decodeOctahedralNormal(shading.xy);
    float3 viewN = normalize(mul((float3x3)camera.view, worldN));
    if (!all(isfinite(viewN)) || dot(viewN, viewN) < 0.5) return 0.0;
    float3 localSh = max(evaluateIrradianceSH(worldN), float3(0.0));
    float maxDonorLum = max((luminance(localSh) / pi) * 5.0, 0.04);
#else
    float3 viewN = normalAt(pixel, center);
    if (dot(viewN, viewN) < 0.5) return 0.0;
    float maxDonorLum = max(luminance(recInfo.rgb) * 16.0, 0.25);
#endif

    float3 V = normalize(-center);
    if (dot(viewN, V) < 0.05) {
        viewN = normalize(viewN + V * (0.05 - dot(viewN, V)));
    }

    float3 up = abs(viewN.y) < 0.95 ? float3(0.0, 1.0, 0.0) : float3(0.0, 0.0, 1.0);
    float3 tangent = normalize(cross(up, viewN));
    float3 bitangent = cross(viewN, tangent);

    float jAngle = ign(float2(halfPixel));
    float jElev = ign(float2(halfPixel) + float2(11.0, 23.0));
    float jStep = ign(float2(halfPixel) + float2(37.0, 13.0));

    const int kRays = 4;
    float3 radSum = 0.0;
    float covSum = 0.0;
    [loop]
    for (int r = 0; r < kRays; ++r) {
        float u1 = (float(r) + frac(jElev + float(r) * 0.61803398)) / float(kRays);
        float u2 = frac(jAngle + float(r) / float(kRays));
        float sin2 = clamp(u1, 0.06, 0.94);
        float sinTheta = sqrt(sin2);
        float cosTheta = sqrt(1.0 - sin2);
        float phi = 2.0 * pi * u2;
        float3 dir = normalize(tangent * (cos(phi) * sinTheta) +
                               bitangent * (sin(phi) * sinTheta) +
                               viewN * cosTheta);
        float4 hit = traceScreenRay(pixel, center, viewN, dir, maxDonorLum, frac(jStep + float(r) * 0.37));
        radSum += hit.rgb;
        covSum += hit.a;
    }

    float invN = 1.0 / float(kRays);
    // Unbiased Monte Carlo hit irradiance (pi * E[L_hit]) and hemisphere coverage in [0, 1].
    return float4(pi * radSum * invN, saturate(covSum * invN));
}

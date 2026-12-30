// Spec 0281 / ADR 0318 D1: depth-absorbing, refracting, shoreline-foam water surface pass.
// Runs post-opaque / post-projected-decals and pre-transparent in linear HDR with zero RHI changes:
// reads pre-water HDR sceneColor (binding 1) and opaque scene depthImage (binding 2), performs exact
// fragment occlusion (fragCoord.z > sceneDepth -> discard), and blends physically motivated coastal
// water shading (Beer-Lambert absorption, depth-rejected refraction, 4-octave flowing ripples,
// depth-difference shoreline/obstacle foam, Schlick Fresnel SH sky reflection, GGX sun specular,
// shoreline edge feathering, and scene fog).

#include "../deferred_opaque_probe/camera.slang"
#include "../deferred_opaque_probe/diffuse_lighting.slang"

struct WaterSurfaceGpuRecord {
    // Column-major 4x4 transform mapping unit XZ plane [-0.5, +0.5]^2 (y == 0) -> world.
    float4 surfaceCol0;
    float4 surfaceCol1;
    float4 surfaceCol2;
    float4 surfaceCol3;
    // Linear HDR shallow water tint RGB + shallowDepthMeters (w).
    float4 shallowColorAndDepth;
    // Linear HDR deep water color RGB + maxOpacity [0, 1] (w).
    float4 deepColorAndOpacity;
    // Linear HDR shoreline foam color RGB + foamIntensity (w).
    float4 foamColorAndIntensity;
    // x: depthAbsorption, y: foamDepthMeters, z: foamScale, w: shoreWashSpeed
    float4 absorptionAndFoam;
    // x: waveScale, y: waveStrength, z: waveSpeed, w: vertexWaveAmplitude
    float4 waveParams;
    // x: flowDirX, y: flowDirZ, z: refractionStrength, w: fresnelBias
    float4 flowAndOptics;
    // x: roughness, y: sunSpecularStrength, z: timeSeconds, w: edgeFadeDepth
    float4 lightingAndTime;
    // Spec 0314 / ADR 0348: x: reflectionStrength [0,1], y: reflectionMaxDistance (>0),
    // z: reflectionThickness (>0), w: reflectionDistortion [0,1].
    float4 reflectionParams;
    // Spec 0335 / ADR 0369: ripple normal map, flowmap, planar reflection & shallow caustics.
    float4 normalMapParams;         // x: scale, y: strength, z: detailScale, w: flowSpeed
    float4 flowMapParams;           // x: flowStrength, y: cycleSpeed, z: foamBoost, w: causticsStrength
    float4 planarAndCausticsParams; // x: planarStrength, y: planarDistortion, z: causticsScale, w: rainRippleIntensity (Spec 0360)
};

static const uint kWaterFlagHasEnvironment = 1u;
static const uint kWaterFlagProbeGi = 2u;
static const uint kWaterFlagSpecularGi = 4u;
static const uint kWaterFlagBlackSky = 8u;
static const uint kWaterFlagHasPlanarReflection = 16u;

struct WaterSurfacePush {
    float4x4 inverseRelativeProjection;
    float2 inverseExtent;
    uint firstInstance;
    uint flags;
    float4 planarScreenToUv;
};

[[vk::push_constant]]
ConstantBuffer<WaterSurfacePush> push;

[[vk::binding(1, 0)]]
Sampler2D<float4> sceneColor;

[[vk::binding(2, 0)]]
Sampler2D<float> depthImage;

[[vk::binding(3, 0)]]
SamplerCube environmentSampler;

[[vk::binding(4, 0)]]
Sampler2D<float4> normalMapSampler;

[[vk::binding(5, 0)]]
Sampler2D<float4> flowMapSampler;

[[vk::binding(6, 0)]]
Sampler2D<float4> planarReflectionSampler;

[[vk::binding(9, 0)]]
StructuredBuffer<WaterSurfaceGpuRecord> waterRecordsVert;

[[vk::binding(10, 0)]]
StructuredBuffer<WaterSurfaceGpuRecord> waterRecordsFrag;

#ifdef ATLANTIS_WATER_GI
#include "../diffuse_gi/roma_common.slang"
[[vk::binding(11, 0)]]
StructuredBuffer<WorldProbeParams> probeParamsBuf;
[[vk::binding(12, 0)]]
StructuredBuffer<WorldProbeSlot> probeSlots;
#endif

static const float kWaterPi = 3.14159265359;

float4x4 matrixFromColumns(float4 c0, float4 c1, float4 c2, float4 c3) {
    return transpose(float4x4(c0, c1, c2, c3));
}

struct VertexInput {
    [[vk::location(0)]] float3 position;
    uint instanceIndex : SV_VulkanInstanceID;
};

struct Varying {
    float4 position : SV_Position;
    float3 worldPos : TEXCOORD0;
    float3 baseUp : TEXCOORD1;
    nointerpolation uint recordIndex : TEXCOORD2;
    float2 localUv : TEXCOORD3;
};

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    uint idx = push.firstInstance + input.instanceIndex;
    WaterSurfaceGpuRecord rec = waterRecordsVert[idx];
    float4x4 surfaceToWorld = matrixFromColumns(rec.surfaceCol0, rec.surfaceCol1, rec.surfaceCol2, rec.surfaceCol3);
    float3 worldPos = mul(surfaceToWorld, float4(input.position, 1.0)).xyz;
    float3 baseUp = normalize(rec.surfaceCol1.xyz);

    float amp = rec.waveParams.w;
    if (amp > 1e-5) {
        float wScale = max(rec.waveParams.x, 0.01);
        float t = rec.lightingAndTime.z * rec.waveParams.z;
        float2 flow = rec.flowAndOptics.xy;
        float2 p = worldPos.xz * wScale * 0.45 - flow * (t * 0.65);
        float swell = sin(p.x * 1.15 + p.y * 0.72 + t * 0.95) * 0.58 +
                      cos(p.x * -0.68 + p.y * 1.38 - t * 0.78) * 0.42;
        worldPos += baseUp * (swell * amp);
    }

    output.worldPos = worldPos;
    output.baseUp = baseUp;
    output.recordIndex = idx;
    output.localUv = input.position.xz + float2(0.5, 0.5);
    output.position = mul(camera.projection, mul(camera.view, float4(worldPos, 1.0)));
    return output;
}

float hash21(float2 p) {
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float valueNoise2D(float2 p) {
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = hash21(i + float2(0.0, 0.0));
    float b = hash21(i + float2(1.0, 0.0));
    float c = hash21(i + float2(0.0, 1.0));
    float d = hash21(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

float foamFbm(float2 p) {
    float v = 0.0;
    v += 0.58 * valueNoise2D(p);
    v += 0.28 * valueNoise2D(p * 2.07 + float2(17.3, 9.1));
    v += 0.14 * valueNoise2D(p * 4.31 + float2(5.7, 29.4));
    return v;
}

// Analytical 4-octave directional flow wave height (x) and XZ gradient (yz).
float3 evaluateWaveHeightAndGrad(float2 xz, float waveScale, float2 flowDir, float phase) {
    float2 p = xz * waveScale;
    float2 drift = flowDir * phase;

    // Four non-collinear directional wave octaves (frequencies chosen to avoid visible tiling).
    float2 d0 = float2(0.86, 0.51);
    float2 d1 = float2(-0.42, 0.91);
    float2 d2 = float2(0.28, -0.96);
    float2 d3 = float2(-0.92, -0.39);

    float ph0 = dot(p - drift * 0.85, d0) * 1.00 + phase * 1.15;
    float ph1 = dot(p - drift * 1.10, d1) * 1.83 - phase * 1.48;
    float ph2 = dot(p - drift * 1.40, d2) * 3.17 + phase * 2.05;
    float ph3 = dot(p - drift * 1.75, d3) * 5.41 - phase * 2.72;

    float h0 = sin(ph0) * 0.44;
    float h1 = sin(ph1) * 0.28;
    float h2 = sin(ph2) * 0.17;
    float h3 = sin(ph3) * 0.11;

    float2 g = float2(0.0, 0.0);
    g += d0 * (cos(ph0) * 0.44 * 1.00);
    g += d1 * (cos(ph1) * 0.28 * 1.83);
    g += d2 * (cos(ph2) * 0.17 * 3.17);
    g += d3 * (cos(ph3) * 0.11 * 5.41);

    return float3(h0 + h1 + h2 + h3, g.x, g.y);
}

// Spec 0314: 2-band domain-warped ripple normals with camera-distance high-frequency attenuation
// to eliminate parallel tiling stripes from mid-altitude RTS cameras.
float3 evaluateDomainWarpedWaveHeightAndGrad(float2 xz, float waveScale, float2 flowDir, float phase, float camDist) {
    float2 p = xz * waveScale;
    float2 drift = flowDir * phase;

    // Low-frequency domain warp breaks periodic grid alignment across wide river reaches.
    float2 warpCoord = p * 0.19 - drift * 0.14;
    float2 warp = float2(
        valueNoise2D(warpCoord) - 0.5,
        valueNoise2D(warpCoord + float2(31.7, 14.2)) - 0.5
    ) * 1.35;
    float2 pw = p + warp;

    // Band 1: medium river swells along golden-angle-separated wavevectors.
    float2 d0 = float2(0.891, 0.454);
    float2 d1 = float2(-0.574, 0.819);
    float2 d2 = float2(0.174, -0.985);

    float ph0 = dot(pw - drift * 0.82, d0) * 0.92 + phase * 1.05;
    float ph1 = dot(pw - drift * 1.08, d1) * 1.61 - phase * 1.36;
    float ph2 = dot(pw - drift * 1.32, d2) * 2.53 + phase * 1.82;

    float h = sin(ph0) * 0.42 + sin(ph1) * 0.27 + sin(ph2) * 0.16;
    float2 g = d0 * (cos(ph0) * 0.42 * 0.92)
             + d1 * (cos(ph1) * 0.27 * 1.61)
             + d2 * (cos(ph2) * 0.16 * 2.53);

    // Band 2: fine capillary ripples attenuated smoothly with camera distance.
    float detailFade = 1.0 - smoothstep(25.0, 140.0, camDist);
    if (detailFade > 1e-3) {
        float2 d3 = float2(-0.883, -0.469);
        float2 d4 = float2(0.423, -0.906);
        float ph3 = dot(pw - drift * 1.55, d3) * 3.89 - phase * 2.35;
        float ph4 = dot(pw - drift * 1.85, d4) * 5.71 + phase * 2.95;
        h += (sin(ph3) * 0.10 + sin(ph4) * 0.05) * detailFade;
        g += (d3 * (cos(ph3) * 0.10 * 3.89) + d4 * (cos(ph4) * 0.05 * 5.71)) * detailFade;
    }

    return float3(h, g.x, g.y);
}

float waterInterleavedGradientNoise(float2 pixelCoord) {
    return frac(52.9829189 * frac(dot(pixelCoord, float2(0.06711056, 0.00583715))));
}

// Spec 0314 / ADR 0348: inline screen-space reflection ray-march against opaque depthImage + sceneColor.
float4 traceWaterSsr(float3 worldOrigin, float3 reflDir, float2 fragPixel, float maxDistance, float baseThickness) {
    float3 startView = mul(camera.view, float4(worldOrigin, 1.0)).xyz;
    if (startView.z >= -0.15) {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    float3 endWorld = worldOrigin + reflDir * maxDistance;
    float3 endView = mul(camera.view, float4(endWorld, 1.0)).xyz;
    float effectiveMaxDist = maxDistance;
    if (endView.z > -0.15) {
        float denom = endView.z - startView.z;
        if (abs(denom) < 1e-5) {
            return float4(0.0, 0.0, 0.0, 0.0);
        }
        float tClip = saturate((-0.15 - startView.z) / denom);
        if (tClip <= 0.01) {
            return float4(0.0, 0.0, 0.0, 0.0);
        }
        endView = lerp(startView, endView, tClip);
        effectiveMaxDist = maxDistance * tClip;
    }

    float4 startClip = mul(camera.projection, float4(startView, 1.0));
    float4 endClip = mul(camera.projection, float4(endView, 1.0));

    float jitter = waterInterleavedGradientNoise(fragPixel);
    static const int kLinearSteps = 24;
    static const int kBinarySteps = 5;

    float prevS = 0.0;
    bool hit = false;
    float hitS = 0.0;
    float2 hitUv = float2(0.0, 0.0);

    for (int i = 0; i < kLinearSteps; ++i) {
        float u = (float(i) + 0.35 + jitter * 0.65) / float(kLinearSteps);
        float s = lerp(u, u * u, 0.30);
        float4 sampleClip = lerp(startClip, endClip, s);
        if (sampleClip.w <= 1e-4) {
            break;
        }
        float2 uv = (sampleClip.xy / sampleClip.w) * 0.5 + 0.5;
        if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0) {
            break;
        }

        float sampledDepth = depthImage.SampleLevel(uv, 0.0);
        if (sampledDepth < 0.999999) {
            float sceneDist = camera.projection[2][3] / (sampledDepth + camera.projection[2][2]);
            float rayDist = -lerp(startView.z, endView.z, s);
            float depthDiff = rayDist - sceneDist;
            float travelDist = s * effectiveMaxDist;
            float thick = baseThickness * (1.0 + 0.08 * travelDist);
            float stepViewDelta = abs(endView.z - startView.z) * max(s - prevS, 1.0 / float(kLinearSteps));
            float coarseThick = max(thick, stepViewDelta * 1.25);

            if (depthDiff > 0.0 && depthDiff < coarseThick) {
                float lo = prevS;
                float hi = s;
                float refinedS = s;
                float2 refinedUv = uv;
                float refinedSceneDist = sceneDist;
                float refinedDiff = depthDiff;

                for (int b = 0; b < kBinarySteps; ++b) {
                    float mid = 0.5 * (lo + hi);
                    float4 midClip = lerp(startClip, endClip, mid);
                    if (midClip.w <= 1e-4) {
                        hi = mid;
                        continue;
                    }
                    float2 midUv = (midClip.xy / midClip.w) * 0.5 + 0.5;
                    float midDepth = depthImage.SampleLevel(midUv, 0.0);
                    if (midDepth < 0.999999) {
                        float midSceneDist = camera.projection[2][3] / (midDepth + camera.projection[2][2]);
                        float midRayDist = -lerp(startView.z, endView.z, mid);
                        float midDiff = midRayDist - midSceneDist;
                        if (midDiff > 0.0) {
                            hi = mid;
                            refinedS = mid;
                            refinedUv = midUv;
                            refinedSceneDist = midSceneDist;
                            refinedDiff = midDiff;
                        } else {
                            lo = mid;
                        }
                    } else {
                        lo = mid;
                    }
                }

                float finalTravel = refinedS * effectiveMaxDist;
                float finalThick = baseThickness * (1.0 + 0.08 * finalTravel);
                float2 refinedNdc = refinedUv * 2.0 - 1.0;
                float3 hitRel = mul(push.inverseRelativeProjection, float4(refinedNdc, 0.0, 1.0)).xyz * refinedSceneDist;
                float hitWorldY = camera.cameraWorldPosition.y + hitRel.y;

                if (refinedDiff >= 0.0 && refinedDiff <= finalThick && hitWorldY >= worldOrigin.y - 0.15) {
                    hit = true;
                    hitS = refinedS;
                    hitUv = refinedUv;
                    break;
                }
            }
        }
        prevS = s;
    }

    if (!hit) {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    float2 edgeDist = min(hitUv, 1.0 - hitUv);
    float edgeFade = saturate(min(edgeDist.x, edgeDist.y) / 0.08);
    float distFade = 1.0 - smoothstep(0.75, 1.0, (hitS * effectiveMaxDist) / maxDistance);
    float confidence = edgeFade * distFade;
    float3 color = sceneColor.SampleLevel(hitUv, 0.0).rgb;
    return float4(color, confidence);
}

float ggxDistribution(float NoH, float alpha) {
    float a2 = alpha * alpha;
    float denom = NoH * NoH * (a2 - 1.0) + 1.0;
    return a2 / max(kWaterPi * denom * denom, 1e-5);
}

float schlickG1(float NoX, float k) {
    return NoX / max(NoX * (1.0 - k) + k, 1e-5);
}

// Multi-scale mip-filtered ripple normal with organic domain warp, spatial wind-gust slick patches,
// asynchronous dual-phase flowmap advection, and camera-distance capillary attenuation.
float2 evaluateTexturedRippleSlope(
    float2 worldXz, float2 localUv, WaterSurfaceGpuRecord rec, float camDist,
    out float flowFoam, out float extraRoughness) {
    flowFoam = 0.0;
    extraRoughness = 0.0;
    float sA = max(rec.normalMapParams.x, 0.005);
    float strength = clamp(rec.normalMapParams.y, 0.0, 2.0);
    float sB = sA * max(rec.normalMapParams.z, 0.1);
    float sMacro = sA * 0.24;
    float nSpeed = rec.normalMapParams.w;
    float t = rec.lightingAndTime.z;
    float2 baseFlow = rec.flowAndOptics.xy;
    float flowStrength = max(rec.flowMapParams.x, 0.0);

    // Smooth world-space domain warp prevents periodic tile rows across long river reaches.
    float2 warpCoord = worldXz * (sA * 0.16) - baseFlow * (t * nSpeed * 0.014);
    float2 uvWarp = float2(valueNoise2D(warpCoord) - 0.5,
                           valueNoise2D(warpCoord + float2(19.7, 43.1)) - 0.5) * 0.36;

    // Large-scale organic wind streaks ("cat's paws"): calm glassy slicks alternate with ruffled patches.
    float2 windCoord = worldXz * 0.032 - baseFlow * (t * 0.022);
    float windNoise = 0.62 * valueNoise2D(windCoord) +
                      0.38 * valueNoise2D(windCoord * 2.17 + float2(13.4, 29.1));
    float windPatch = lerp(0.24, 1.16, smoothstep(0.26, 0.76, windNoise));

    // Distance-based capillary attenuation keeps far views silky while folding sub-pixel chop into roughness.
    float detailFade = 1.0 - smoothstep(26.0, 110.0, camDist);
    float midFade = lerp(0.32, 1.0, 1.0 - smoothstep(38.0, 155.0, camDist));

    // Irrational rotations separate macro, mid, and capillary layers with zero shared grid axis.
    float2 rotB = float2(0.8387 * worldXz.x - 0.5446 * worldXz.y,
                         0.5446 * worldXz.x + 0.8387 * worldXz.y);
    float2 rotM = float2(-0.3746 * worldXz.x - 0.9272 * worldXz.y,
                          0.9272 * worldXz.x - 0.3746 * worldXz.y);

    float3 nMacro = normalMapSampler.Sample(rotM * sMacro + uvWarp * 0.5 - baseFlow * (t * nSpeed * 0.35 * sMacro)).xyz * 2.0 - 1.0;
    float3 nA;
    float3 nB;
    if (flowStrength > 1e-4) {
        float4 flowSample = flowMapSampler.Sample(localUv);
        float2 localFlow = baseFlow + (flowSample.rg * 2.0 - 1.0) * flowStrength;
        flowFoam = flowSample.b * max(rec.flowMapParams.z, 0.0);
        float cycle = max(rec.flowMapParams.y, 0.05);
        // Spatial phase jitter breaks global lockstep pulsing across wide river reaches.
        float phaseJitter = valueNoise2D(worldXz * 0.055) * 0.85;
        float p0 = frac(t * cycle + phaseJitter);
        float p1 = frac(t * cycle + phaseJitter + 0.5);
        float wBlend = abs(2.0 * p0 - 1.0);
        float2 advA = localFlow * (nSpeed * sA);
        float2 advB = float2(localFlow.y * 0.65 - localFlow.x * 0.55,
                             -localFlow.x * 0.65 - localFlow.y * 0.55) * (nSpeed * sB);
        float2 baseA = worldXz * sA + uvWarp;
        float2 baseB = rotB * sB - uvWarp * 0.75;
        float3 a0 = normalMapSampler.Sample(baseA - advA * p0).xyz * 2.0 - 1.0;
        float3 a1 = normalMapSampler.Sample(baseA - advA * p1).xyz * 2.0 - 1.0;
        float3 b0 = normalMapSampler.Sample(baseB - advB * p0).xyz * 2.0 - 1.0;
        float3 b1 = normalMapSampler.Sample(baseB - advB * p1).xyz * 2.0 - 1.0;
        nA = lerp(a0, a1, wBlend);
        nB = lerp(b0, b1, wBlend);
    } else {
        float2 uvA = worldXz * sA + uvWarp - baseFlow * (t * nSpeed * sA);
        float2 crossFlow = float2(-baseFlow.y * 0.72 + baseFlow.x * 0.69,
                                  baseFlow.x * 0.72 + baseFlow.y * 0.69);
        float2 uvB = rotB * sB - uvWarp * 0.75 - crossFlow * (t * nSpeed * 0.82 * sB);
        nA = normalMapSampler.Sample(uvA).xyz * 2.0 - 1.0;
        nB = normalMapSampler.Sample(uvB).xyz * 2.0 - 1.0;
    }
    float2 macroSlope = nMacro.xy * (0.42 * strength * lerp(0.50, 1.10, windPatch));
    float2 rippleSlope = (nA.xy * midFade + nB.xy * (0.72 * detailFade)) * (0.58 * strength * windPatch);
    extraRoughness = saturate(strength * windPatch * (1.0 - detailFade) * 0.08);
    return (macroSlope + rippleSlope) / max(nA.z * nB.z * nMacro.z, 0.35);
}

// Analytical dual-layer shallow underwater solar caustics.
float evaluateShallowCaustics(float2 xz, float scale, float t) {
    float2 p0 = xz * scale;
    float2 p1 = float2(0.766 * p0.x - 0.643 * p0.y, 0.643 * p0.x + 0.766 * p0.y) * 1.37;
    float c0 = abs(sin(p0.x + sin(p0.y * 1.25 + t * 1.1)) + cos(p0.y + cos(p0.x * 1.15 - t * 0.9)));
    float c1 = abs(sin(p1.x - cos(p1.y * 1.18 - t * 1.3)) + cos(p1.y + sin(p1.x * 1.22 + t * 0.85)));
    float net0 = pow(saturate(1.0 - 0.5 * c0), 3.0);
    float net1 = pow(saturate(1.0 - 0.5 * c1), 3.0);
    return saturate(net0 * 0.65 + net1 * 0.55);
}

// Spec 0360 / ADR 0394 D4: single jittered Voronoi expanding concentric raindrop ring layer.
float2 evaluateRainRippleLayer(float2 worldXz, float timeSeconds, float cellScale, float cycleSpeed,
                               float2 seedOffset, out float impactSparkle) {
    impactSparkle = 0.0;
    float2 p = worldXz * cellScale;
    float2 cell = floor(p);
    float2 f = frac(p);
    float2 totalSlope = float2(0.0, 0.0);
    [unroll]
    for (int dy = -1; dy <= 1; ++dy) {
        [unroll]
        for (int dx = -1; dx <= 1; ++dx) {
            float2 c = cell + float2(float(dx), float(dy));
            float phaseHash = hash21(c + seedOffset + float2(73.1, 51.4));
            float cycleTime = timeSeconds * cycleSpeed + phaseHash;
            float cycleId = floor(cycleTime);
            float age = frac(cycleTime);
            float2 cycleSeed = c + cycleId * float2(13.7, 29.3) + seedOffset;
            float2 dropOffset = float2(0.18 + 0.64 * hash21(cycleSeed),
                                       0.18 + 0.64 * hash21(cycleSeed + float2(37.2, 19.8)));
            float2 dVec = f - (float2(float(dx), float(dy)) + dropOffset);
            float dist = length(dVec);
            float ringRadius = age * 0.72;
            float delta = dist - ringRadius;
            float waveWidth = 0.085 + 0.055 * age;
            float env = exp(-(delta * delta) / (waveWidth * waveWidth));
            float lifeFade = smoothstep(0.0, 0.06, age) * (1.0 - age) * (1.0 - age);
            float radialMask = 1.0 - smoothstep(0.58, 0.86, dist);
            float2 dir = dVec / max(dist, 1e-4);
            totalSlope += dir * (-sin(delta * 38.0) * env * lifeFade * radialMask);
            float splash = (1.0 - smoothstep(0.0, 0.11, dist)) * (1.0 - smoothstep(0.0, 0.16, age));
            impactSparkle = max(impactSparkle, splash);
        }
    }
    return totalSlope;
}

float2 evaluateWaterRainRipples(float2 worldXz, float timeSeconds, float intensity, float camDist,
                                out float extraRoughness, out float impactSparkle) {
    extraRoughness = 0.0;
    impactSparkle = 0.0;
    float distFade = 1.0 - smoothstep(18.0, 95.0, camDist);
    float strength = clamp(intensity, 0.0, 2.0) * distFade;
    if (strength <= 1e-3) return float2(0.0, 0.0);
    float sp0 = 0.0;
    float sp1 = 0.0;
    float2 s0 = evaluateRainRippleLayer(worldXz, timeSeconds, 0.58, 0.72, float2(11.3, 47.9), sp0);
    float2 s1 = evaluateRainRippleLayer(worldXz, timeSeconds, 1.05, 1.18, float2(83.7, 21.1), sp1);
    extraRoughness = saturate(0.05 * strength);
    impactSparkle = saturate((sp0 * 0.65 + sp1 * 0.45) * strength);
    return (s0 * 0.55 + s1 * 0.35) * strength;
}

[shader("fragment")]
float4 fragmentMain(Varying input, float4 fragCoord : SV_Position) : SV_Target {
    int3 pixelAddr = int3(int2(fragCoord.xy), 0);
    float sceneDepth = depthImage.Load(pixelAddr);

    // Exact hardware-equivalent opaque depth occlusion (no dual DepthRead+ShaderRead layout required).
    if (fragCoord.z > sceneDepth) {
        discard;
    }

    WaterSurfaceGpuRecord rec = waterRecordsFrag[input.recordIndex];

    bool isSky = (sceneDepth >= 1.0);
    float safeDepth = isSky ? 0.999999 : sceneDepth;
    float2 baseUv = fragCoord.xy * push.inverseExtent;
    float2 ndc = baseUv * 2.0 - 1.0;
    float viewDistance = camera.projection[2][3] / (safeDepth + camera.projection[2][2]);
    float3 relativeUnderwater = mul(push.inverseRelativeProjection, float4(ndc, 0.0, 1.0)).xyz * viewDistance;
    float3 underwaterWorldPos = camera.cameraWorldPosition + relativeUnderwater;

    float waterDepth = isSky ? 50.0 : max(0.0, input.worldPos.y - underwaterWorldPos.y);
    float rayThickness = isSky ? 50.0 : max(0.0, length(input.worldPos - underwaterWorldPos));

    // Analytical wave ripples and optional mip-filtered dual-layer normal map + flowmap.
    float reflStrength = clamp(rec.reflectionParams.x, 0.0, 1.0);
    float waveScale = max(rec.waveParams.x, 0.01);
    float waveStrength = max(rec.waveParams.y, 0.0);
    float wavePhase = rec.lightingAndTime.z * rec.waveParams.z;
    float2 flowDir = rec.flowAndOptics.xy;
    float3 toCamera = camera.cameraWorldPosition - input.worldPos;
    float camDist = length(toCamera);
    float3 waveHG = (reflStrength > 0.0)
        ? evaluateDomainWarpedWaveHeightAndGrad(input.worldPos.xz, waveScale, flowDir, wavePhase, camDist)
        : evaluateWaveHeightAndGrad(input.worldPos.xz, waveScale, flowDir, wavePhase);

    // Gently damp wave slope right at the 0-depth shoreline contact for clean edge readability.
    float depthSlopeMask = saturate(waterDepth * 2.5 + 0.25);
    float3 baseUp = normalize(input.baseUp);
    float flowFoam = 0.0;
    float rippleExtraRoughness = 0.0;
    float rainImpactSparkle = 0.0;
    float2 normalSlope = -waveHG.yz * waveStrength;
    if (rec.normalMapParams.y > 1e-4) {
        float2 texSlope = evaluateTexturedRippleSlope(
            input.worldPos.xz, input.localUv, rec, camDist, flowFoam, rippleExtraRoughness);
        // Keep macro swell subtle when high-frequency textured ripple normals drive micro-detail.
        normalSlope = normalSlope * 0.25 + texSlope;
    } else if (rec.flowMapParams.x > 1e-4 && rec.flowMapParams.z > 1e-4) {
        flowFoam = flowMapSampler.Sample(input.localUv).b * rec.flowMapParams.z;
    }
    if (rec.planarAndCausticsParams.w > 1e-4) {
        float rainRough = 0.0;
        float2 rainSlope = evaluateWaterRainRipples(
            input.worldPos.xz, rec.lightingAndTime.z, rec.planarAndCausticsParams.w, camDist, rainRough, rainImpactSparkle);
        normalSlope += rainSlope;
        rippleExtraRoughness += rainRough;
    }
    float3 N = normalize(baseUp + float3(normalSlope.x, 0.0, normalSlope.y) * depthSlopeMask);

    float3 V = toCamera / max(camDist, 1e-5);
    float NoV = max(dot(N, V), 0.001);

    // Depth-rejected screen-space underwater refraction (prevents foreground pier/unit smearing).
    float refractStrength = max(rec.flowAndOptics.z, 0.0) * saturate(waterDepth / 1.4);
    float2 edgeMargin = min(baseUv, 1.0 - baseUv);
    float marginMask = saturate(min(edgeMargin.x, edgeMargin.y) * 14.0);
    float2 minUv = push.inverseExtent * 0.5;
    float2 maxUv = 1.0 - minUv;
    float2 refractUv = clamp(baseUv + N.xz * (refractStrength * marginMask), minUv, maxUv);
    float refractDepth = depthImage.SampleLevel(refractUv, 0.0);
    float2 sampleUv = (refractDepth < fragCoord.z) ? baseUv : refractUv;
    float3 refractedScene = sceneColor.SampleLevel(sampleUv, 0.0).rgb;

    // Beer-Lambert depth absorption and shallow-to-deep color grading.
    float absorption = max(rec.absorptionAndFoam.x, 0.01);
    float shallowDepth = max(rec.shallowColorAndDepth.w, 0.05);
    float transmittance = exp(-absorption * rayThickness);
    float shallowWeight = exp(-waterDepth / shallowDepth);
    float3 shallowTint = rec.shallowColorAndDepth.rgb;
    float3 deepColor = rec.deepColorAndOpacity.rgb;
    float3 waterBodyTint = lerp(deepColor, shallowTint, shallowWeight);

    // Transmit refracted seabed (and submerged projected decals!) modulated by shallow tint, absorbing into deepColor.
    float3 tintedSeabed = refractedScene * lerp(float3(1.0, 1.0, 1.0), saturate(shallowTint * 1.4 + 0.35), saturate(1.0 - shallowWeight * 0.75));
    float causticsStrength = max(rec.flowMapParams.w, 0.0);
    if (causticsStrength > 1e-4 && !isSky && camera.directionalLightCount > 0u) {
        float3 Lc = normalize(-camera.directionalLights[0].direction);
        float sunUp = saturate(dot(baseUp, Lc)) * evaluateCloudShadowFactor(input.worldPos, Lc, camera.skyAtmosphere);
        float cScale = max(rec.planarAndCausticsParams.z, 0.05);
        float caust = evaluateShallowCaustics(underwaterWorldPos.xz, cScale, rec.lightingAndTime.z * max(rec.waveParams.z, 0.2));
        float depthFade = shallowWeight * smoothstep(0.02, 0.25, waterDepth);
        float3 sunCol = camera.directionalLights[0].color * min(camera.directionalLights[0].intensity, 4.0);
        tintedSeabed += sunCol * (caust * causticsStrength * depthFade * sunUp * 0.22);
    }
    float3 underwaterColor = lerp(waterBodyTint, tintedSeabed, transmittance);

    // Schlick Fresnel reflection: legacy SH sky when reflectionStrength == 0; inline SSR + IBL cubemap fallback when > 0 (Spec 0314).
    float roughness = clamp(rec.lightingAndTime.x + rippleExtraRoughness, 0.02, 0.95);
    float F0 = clamp(rec.flowAndOptics.w, 0.0, 1.0);
    float fresnel = F0 + (1.0 - F0) * pow(1.0 - NoV, 5.0);
    float3 R = reflect(-V, N);
    float3 shRefl = max(evaluateIrradianceSH(normalize(float3(R.x, max(R.y, 0.06), R.z))), float3(0.0, 0.0, 0.0)) / kWaterPi;
    float shMag = shRefl.r + shRefl.g + shRefl.b;
    float skyGrad = saturate(R.y * 0.85 + 0.15);
    float3 fallbackSky = lerp(float3(0.32, 0.42, 0.52), float3(0.14, 0.24, 0.38), skyGrad);
    float3 skyReflection = (shMag > 1e-4) ? (shRefl * 1.15) : fallbackSky;

    bool useProcSky = camera.skyAtmosphere.skyParams0.x > 0.5 && (push.flags & kWaterFlagBlackSky) == 0u;
    bool waterHasSun = camera.directionalLightCount > 0u;
    float3 waterToSun = waterHasSun ? normalize(-camera.directionalLights[0].direction) : float3(0.0, 1.0, 0.0);
    float3 waterSunCol = waterHasSun ? camera.directionalLights[0].color : float3(1.0, 1.0, 1.0);
    float waterSunInt = waterHasSun ? camera.directionalLights[0].intensity : 0.0;
    if (useProcSky) {
        float3 rSky = normalize(float3(R.x, max(R.y, 0.01), R.z));
        skyReflection = evaluateProceduralSky(rSky, waterToSun, waterSunCol, waterSunInt, waterHasSun,
                                              camera.skyAtmosphere, roughness, input.worldPos.xz);
    }

#ifdef ATLANTIS_WATER_GI
    float3 rEnv = normalize(float3(R.x, max(R.y, 0.01), R.z));
    float3 envReflection = ((push.flags & kWaterFlagBlackSky) != 0u)
        ? float3(0.0)
        : (useProcSky
               ? skyReflection
               : (((push.flags & kWaterFlagHasEnvironment) != 0u)
                      ? environmentSampler.SampleLevel(rEnv, roughness * 4.0).rgb
                      : skyReflection));
    float3 waterDiffuseIrr = float3(0.0);
    float waterDiffuseW = 0.0;
    bool hasProbeGi = (push.flags & kWaterFlagProbeGi) != 0u;
    bool hasSpecGi = (push.flags & kWaterFlagSpecularGi) != 0u;
    if (hasProbeGi) {
        float localOcc = 0.0;
        float4 probeRefl = evaluateWorldProbeDualCascadeReflection(
            probeParamsBuf, probeSlots, input.worldPos, baseUp, R, V, localOcc);
        if ((push.flags & kWaterFlagBlackSky) != 0u) localOcc = probeRefl.a;
        envReflection = lerp(envReflection, probeRefl.rgb, saturate(localOcc));
        float4 probeDiff = evaluateWorldProbeDualCascade(
            probeParamsBuf, probeSlots, input.worldPos, baseUp, V);
        waterDiffuseIrr = probeDiff.rgb;
        waterDiffuseW = probeDiff.a;
    }
    float3 reflectionColor = envReflection;
    float reflMix = saturate(fresnel * 0.88);
    float effReflStrength = hasSpecGi ? max(reflStrength, 1.0) : reflStrength;
    if (effReflStrength > 0.0) {
        float reflDistortion = (reflStrength > 0.0) ? clamp(rec.reflectionParams.w, 0.0, 1.0) : 1.0;
        float3 nRefl = normalize(lerp(baseUp, N, reflDistortion));
        float3 rRefl = reflect(-V, nRefl);
        rRefl = normalize(float3(rRefl.x, max(rRefl.y, 0.01), rRefl.z));
        float maxDist = max(rec.reflectionParams.y, 0.5);
        float baseThick = max(rec.reflectionParams.z, 0.05);
        float4 ssr = traceWaterSsr(input.worldPos, rRefl, fragCoord.xy, maxDist, baseThick);
        reflectionColor = lerp(envReflection, ssr.rgb, saturate(ssr.a * effReflStrength));
        reflMix = saturate(lerp(fresnel * 0.88, fresnel, reflStrength));
    }
    float planarStrength = clamp(rec.planarAndCausticsParams.x, 0.0, 1.0);
    if (planarStrength > 1e-4 && (push.flags & kWaterFlagHasPlanarReflection) != 0u) {
        float pDistort = clamp(rec.planarAndCausticsParams.y, 0.0, 0.25) * depthSlopeMask;
        float2 pUv = fragCoord.xy * push.planarScreenToUv.xy + push.planarScreenToUv.zw + N.xz * pDistort;
        if (all(pUv >= 0.001) && all(pUv <= 0.999)) {
            float3 planarRgb = planarReflectionSampler.SampleLevel(pUv, 0.0).rgb;
            if (all(planarRgb >= 0.0)) {
                float2 pEdge = min(pUv, 1.0 - pUv);
                float edgeFade = saturate(min(pEdge.x, pEdge.y) / 0.03);
                reflectionColor = lerp(reflectionColor, planarRgb, planarStrength * edgeFade);
                reflMix = max(reflMix, fresnel);
            }
        }
    }
    float3 surfaceRgb = lerp(underwaterColor, reflectionColor, reflMix);
    if (hasProbeGi && waterDiffuseW > 1e-4) {
        surfaceRgb += shallowTint * (waterDiffuseIrr / kWaterPi) * (shallowWeight * 0.22 * waterDiffuseW);
    }
#else
    float3 reflectionColor = skyReflection;
    float reflMix = saturate(fresnel * 0.88);
    if (reflStrength > 0.0) {
        float reflDistortion = clamp(rec.reflectionParams.w, 0.0, 1.0);
        float3 nRefl = normalize(lerp(baseUp, N, reflDistortion));
        float3 rRefl = reflect(-V, nRefl);
        rRefl = normalize(float3(rRefl.x, max(rRefl.y, 0.01), rRefl.z));

        float3 envFallback = useProcSky
            ? evaluateProceduralSky(rRefl, waterToSun, waterSunCol, waterSunInt, waterHasSun,
                                    camera.skyAtmosphere, roughness, input.worldPos.xz)
            : (((push.flags & kWaterFlagHasEnvironment) != 0u)
                   ? environmentSampler.SampleLevel(rRefl, roughness * 4.0).rgb
                   : skyReflection);

        float maxDist = max(rec.reflectionParams.y, 0.5);
        float baseThick = max(rec.reflectionParams.z, 0.05);
        float4 ssr = traceWaterSsr(input.worldPos, rRefl, fragCoord.xy, maxDist, baseThick);
        reflectionColor = lerp(envFallback, ssr.rgb, saturate(ssr.a * reflStrength));
        reflMix = saturate(lerp(fresnel * 0.88, fresnel, reflStrength));
    }
    float planarStrength = clamp(rec.planarAndCausticsParams.x, 0.0, 1.0);
    if (planarStrength > 1e-4 && (push.flags & kWaterFlagHasPlanarReflection) != 0u) {
        float pDistort = clamp(rec.planarAndCausticsParams.y, 0.0, 0.25) * depthSlopeMask;
        float2 pUv = fragCoord.xy * push.planarScreenToUv.xy + push.planarScreenToUv.zw + N.xz * pDistort;
        if (all(pUv >= 0.001) && all(pUv <= 0.999)) {
            float3 planarRgb = planarReflectionSampler.SampleLevel(pUv, 0.0).rgb;
            if (all(planarRgb >= 0.0)) {
                float2 pEdge = min(pUv, 1.0 - pUv);
                float edgeFade = saturate(min(pEdge.x, pEdge.y) / 0.03);
                reflectionColor = lerp(reflectionColor, planarRgb, planarStrength * edgeFade);
                reflMix = max(reflMix, fresnel);
            }
        }
    }

    float3 surfaceRgb = lerp(underwaterColor, reflectionColor, reflMix);
#endif

    // Direct sun GGX specular sparkle + gentle diffuse scattering on wave crests.
    float sunSpecStrength = max(rec.lightingAndTime.y, 0.0);
    if (camera.directionalLightCount > 0u) {
        float3 L = normalize(-camera.directionalLights[0].direction);
        float NoL = max(dot(N, L), 0.0);
        if (NoL > 0.0) {
            float cloudVis = evaluateCloudShadowFactor(input.worldPos, L, camera.skyAtmosphere);
            float3 sunRad = camera.directionalLights[0].color * (camera.directionalLights[0].intensity * cloudVis);
            float3 H = normalize(V + L);
            float NoH = max(dot(N, H), 0.0);
            float VoH = max(dot(V, H), 0.0);
            float alpha = roughness * roughness;
            float D = ggxDistribution(NoH, alpha);
            float k = (roughness + 1.0);
            k = (k * k) * 0.125;
            float G = schlickG1(NoV, k) * schlickG1(NoL, k);
            float F = F0 + (1.0 - F0) * pow(1.0 - VoH, 5.0);
            float spec = (D * G * F) / max(4.0 * NoV * NoL, 1e-4);
            surfaceRgb += sunRad * (spec * NoL * sunSpecStrength);
            // Subtle shallow subsurface forward-scatter boost when sun illuminates shallow turquoise water.
            surfaceRgb += shallowTint * sunRad * (shallowWeight * 0.08 * NoL);
        }
    }

    // Automatic depth-difference shoreline & obstacle foam + animated shore-wash bands.
    float foamDepth = max(rec.absorptionAndFoam.y, 0.01);
    float foamScale = max(rec.absorptionAndFoam.z, 0.02);
    float washSpeed = rec.absorptionAndFoam.w;
    float foamIntensity = max(rec.foamColorAndIntensity.w, 0.0);
    float foamMask = 0.0;
    if (foamIntensity > 1e-4) {
        float shoreProx = 1.0 - smoothstep(0.0, foamDepth, waterDepth);
        float2 foamUv = input.worldPos.xz * foamScale - flowDir * (rec.lightingAndTime.z * 0.25);
        float nFoam = foamFbm(foamUv);
        float washWave = 0.5 + 0.5 * sin(waterDepth * 13.0 - rec.lightingAndTime.z * washSpeed + nFoam * 3.8);
        float shoreRim = smoothstep(0.0, 0.24, shoreProx) * (0.45 + 0.55 * washWave);
        float brokenFoam = smoothstep(0.28, 0.72, nFoam + shoreProx * 0.62);
        // Tight white contact line right where water meets terrain, piers, rocks, or wading troops.
        float contactLine = 1.0 - smoothstep(0.0, foamDepth * 0.26, waterDepth);
        float crestFoam = smoothstep(0.52, 0.96, waveHG.x) * 0.14 * saturate(waterDepth / 0.8);
        foamMask = saturate((shoreRim * brokenFoam + contactLine * (0.55 + 0.45 * nFoam) + crestFoam) * foamIntensity);
    }
    if (flowFoam > 1e-4) {
        foamMask = saturate(foamMask + flowFoam * saturate(waterDepth / 0.15));
    }
    if (rainImpactSparkle > 1e-4) {
        foamMask = saturate(foamMask + rainImpactSparkle * 0.22 * saturate(waterDepth / 0.15));
    }

    // Lit foam color incorporates scene directional/ambient brightness softly so it never glows unnaturally at night.
    float3 foamBase = rec.foamColorAndIntensity.rgb;
#ifdef ATLANTIS_WATER_GI
    if ((push.flags & kWaterFlagProbeGi) != 0u && waterDiffuseW > 1e-4) {
        float3 giScale = max(waterDiffuseIrr / kWaterPi, float3(0.0));
        if (camera.directionalLightCount > 0u) {
            float3 L = normalize(-camera.directionalLights[0].direction);
            giScale += camera.directionalLights[0].color * (0.45 * max(dot(baseUp, L), 0.0));
        }
        foamBase *= lerp(float3(1.0, 1.0, 1.0), min(giScale + float3(0.08), float3(2.5)), 0.65 * waterDiffuseW);
    } else
#endif
    if (camera.directionalLightCount > 0u) {
        float3 L = normalize(-camera.directionalLights[0].direction);
        float foamLight = 0.45 + 0.55 * max(dot(baseUp, L), 0.0);
        foamBase *= lerp(float3(1.0, 1.0, 1.0), camera.directionalLights[0].color * foamLight, 0.35);
    }
    surfaceRgb = lerp(surfaceRgb, foamBase, foamMask);

    // Apply scene height/exponential fog matching deferred resolve.slang.
    if (camera.fog.density > 0.0) {
        float fog = heightFogAmount(input.worldPos);
        float3 fogColor = applyFogSunInscattering(
            camera.fog.color, input.worldPos, camera.cameraWorldPosition,
            camera.directionalLightCount, camera.directionalLights[0].direction,
            camera.directionalLights[0].color, camera.fog.sunInscatter);
#ifdef ATLANTIS_WATER_GI
        if ((push.flags & kWaterFlagProbeGi) != 0u) {
            float3 fogSkyAmb = ((push.flags & kWaterFlagBlackSky) == 0u)
                                   ? (max(camera.irradianceSh[0].rgb * 0.282095, float3(0.0)) / kRomaPi)
                                   : float3(0.0);
            fogColor = modulateFogColorWithWorldProbe(fogColor, float4(waterDiffuseIrr, waterDiffuseW), fogSkyAmb);
        }
#endif
        surfaceRgb = surfaceRgb * (1.0 - fog) + fogColor * fog;
    }

    // Smooth shoreline edge feathering so zero-depth contact never produces jagged triangle intersection seams.
    float edgeFadeDepth = max(rec.lightingAndTime.w, 1e-4);
    float edgeFeather = saturate(waterDepth / edgeFadeDepth);
    float maxOpacity = clamp(rec.deepColorAndOpacity.w, 0.0, 1.0);
    float finalAlpha = saturate(max(edgeFeather * maxOpacity, foamMask * saturate(waterDepth / (edgeFadeDepth * 0.35))));
    if (finalAlpha <= 1e-4) {
        discard;
    }

    return float4(surfaceRgb, finalAlpha);
}

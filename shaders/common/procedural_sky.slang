#ifndef ATLANTIS_PROCEDURAL_SKY_SLANG
#define ATLANTIS_PROCEDURAL_SKY_SLANG

// Spec 0355 / ADR 0389: Shared analytical physical sky & lockstep drifting cloud shadow math.
// 112 B std140 tail inside CameraUniform (offset 14704 -> total 14816 B, +16 B planar <= 16384 B).
struct SkyAtmosphereData {
    // x: enabled (>0.5), y: turbidity [1,10], z: rayleighScale [0,4], w: mieScale [0,4]
    float4 skyParams0;
    // x: mieG [0,0.95], y: sunDiskIntensity [0,100], z: sunDiskCosRadius, w: exposure [0.05,8]
    float4 skyParams1;
    // xyz: zenithTint linear RGB, w: groundHorizonBlend [0,1]
    float4 skyParams2;
    // xyz: horizonTint linear RGB, w: cloudLayerOpacity [0,1]
    float4 skyParams3;
    // xyz: groundAlbedo linear RGB, w: cloudSilverLining [0,4]
    float4 skyParams4;
    // x: cloudCoverage [0,1], y: cloudShadowStrength [0,1], z: cloudScaleMeters (>1), w: cloudSharpness [0.5,8]
    float4 cloudParams0;
    // x: cloudWindOffsetX, y: cloudWindOffsetZ, z: cloudAltitudeMeters (>10), w: reserved
    float4 cloudParams1;
};

static const float kSkyPi = 3.14159265358979323846;

float skyHash21(float2 p) {
    float h = dot(p, float2(127.1, 311.7));
    return frac(sin(h) * 43758.5453123);
}

float skyValueNoise(float2 p) {
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = skyHash21(i);
    float b = skyHash21(i + float2(1.0, 0.0));
    float c = skyHash21(i + float2(0.0, 1.0));
    float d = skyHash21(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

// Tile-free 4-octave rotated FBM cumulus field shared identically by sky dome & ground cloud shadows.
float evaluateCloudCoverage(float2 worldXZ, SkyAtmosphereData sky) {
    float cov = saturate(sky.cloudParams0.x);
    if (cov <= 1e-4) return 0.0;
    float scale = max(sky.cloudParams0.z, 1.0);
    float2 p = (worldXZ + sky.cloudParams1.xy) / scale;
    float sum = 0.0;
    float amp = 0.52;
    const float2x2 rot = float2x2(0.80, -0.60, 0.60, 0.80);
    [unroll]
    for (int oct = 0; oct < 4; ++oct) {
        sum += amp * skyValueNoise(p);
        p = mul(rot, p) * 2.07 + float2(17.3, 9.7);
        amp *= 0.52;
    }
    float threshold = 1.0 - cov;
    float sharpT = saturate((sky.cloudParams0.w - 0.5) / 7.5);
    float soft = lerp(0.42, 0.06, sharpT);
    return smoothstep(threshold - soft, threshold + soft, sum);
}

// Projects worldPos along toSun onto the cloud plane y = cloudAltitudeMeters; exact 1.0 early-out when off.
float evaluateCloudShadowFactor(float3 worldPos, float3 toSun, SkyAtmosphereData sky) {
    float strength = saturate(sky.cloudParams0.y);
    float cov = saturate(sky.cloudParams0.x);
    if (strength <= 1e-4 || cov <= 1e-4) return 1.0;
    float horizonFade = smoothstep(0.02, 0.16, toSun.y);
    if (horizonFade <= 1e-4) return 1.0;
    float alt = max(sky.cloudParams1.z, 10.0);
    float t = max(alt - worldPos.y, 0.0) / max(toSun.y, 0.08);
    float2 cloudXZ = worldPos.xz + toSun.xz * t;
    float density = evaluateCloudCoverage(cloudXZ, sky);
    return 1.0 - strength * horizonFade * density;
}

float skyPhaseHenyeyGreenstein(float cosTheta, float g) {
    float g2 = g * g;
    float denom = max(1.0 + g2 - 2.0 * g * cosTheta, 1e-3);
    return (1.0 - g2) / (4.0 * kSkyPi * denom * sqrt(denom));
}

// Analytical Rayleigh/Mie atmospheric sky + limb-darkened sun disk + lockstep lit cumulus cloud layer.
float3 evaluateProceduralSky(float3 rayDir, float3 sunDirToLight, float3 sunColor, float sunIntensity,
                             bool hasSun, SkyAtmosphereData sky, float roughness,
                             float2 originXZ = float2(0.0, 0.0)) {
    float3 d = normalize(rayDir);
    float3 toSun = hasSun ? normalize(sunDirToLight) : float3(0.0, 1.0, 0.0);
    float sunScale = hasSun ? max(sunIntensity, 0.0) : 0.0;

    float turbidity = clamp(sky.skyParams0.y, 1.0, 10.0);
    float rayleighScale = max(sky.skyParams0.z, 0.0);
    float mieScale = max(sky.skyParams0.w, 0.0);
    float mieG = clamp(sky.skyParams1.x, 0.0, 0.95);
    float exposure = clamp(sky.skyParams1.w, 0.05, 8.0);

    float muY = max(d.y, 0.0);
    float airmass = 1.0 / (muY + 0.15 * pow(max(muY + 0.06, 0.01), 0.72));
    float horizonMix = 1.0 - exp(-airmass * 0.185 * turbidity);
    float sunElev = saturate(toSun.y);
    float cosSun = dot(d, toSun);

    // Physical blue Rayleigh zenith transitioning smoothly into warm/hazy horizon scatter.
    float3 rayleighZenith = float3(0.20, 0.48, 1.00) * max(sky.skyParams2.rgb, float3(0.0)) * rayleighScale;
    float3 horizonBase = max(sky.skyParams3.rgb, float3(0.0)) * (0.45 + 0.55 * saturate(turbidity * 0.25));
    float duskWarmth = (1.0 - sunElev) * (1.0 - sunElev) * saturate(cosSun * 0.5 + 0.5);
    float3 horizonCol = lerp(horizonBase, horizonBase * max(sunColor, float3(0.2)) * 1.35, duskWarmth * 0.65);

    float3 skyRgb = lerp(rayleighZenith, horizonCol, horizonMix);
    if (sunScale > 0.0 && mieScale > 0.0) {
        float effG = lerp(mieG, mieG * 0.55, saturate(roughness));
        float miePhase = skyPhaseHenyeyGreenstein(cosSun, effG);
        float mieAir = 1.0 - exp(-airmass * 0.12 * turbidity);
        skyRgb += sunColor * (sunScale * 0.045 * mieScale * miePhase * (0.35 + 0.65 * mieAir));
    }

    // Crisp limb-darkened solar disk (softened/suppressed for rough water reflections).
    float diskIntensity = max(sky.skyParams1.y, 0.0) * (1.0 - saturate(roughness * 2.2));
    float cloudDensity = 0.0;
    float cloudOpacity = saturate(sky.skyParams3.w);
    if (cloudOpacity > 1e-4 && sky.cloudParams0.x > 1e-4 && d.y > 0.012) {
        float alt = max(sky.cloudParams1.z, 10.0);
        float2 cloudXZ = originXZ + d.xz * (alt / max(d.y, 0.02));
        cloudDensity = evaluateCloudCoverage(cloudXZ, sky);
        if (cloudDensity > 1e-4) {
            // One sunward offset tap approximates bright cloud tops & cool shadowed undersides.
            float stepDist = max(sky.cloudParams0.z, 1.0) * 0.08;
            float sunwardCov = evaluateCloudCoverage(cloudXZ + toSun.xz * stepDist, sky);
            float selfLit = saturate(1.0 - (sunwardCov - cloudDensity) * 1.35 - cloudDensity * 0.38);
            float silver = hasSun ? (skyPhaseHenyeyGreenstein(cosSun, 0.72) * max(sky.skyParams4.w, 0.0) * 0.35) : 0.0;
            float3 cloudSun = sunColor * (sunScale * 0.14 * (selfLit + silver));
            float3 cloudAmb = lerp(rayleighZenith * 0.55, horizonCol * 0.72, 0.65);
            float3 cloudLit = cloudAmb + cloudSun;
            float distFade = smoothstep(0.012, 0.17, d.y);
            float alpha = saturate(cloudDensity * cloudOpacity * distFade * (1.0 - saturate(roughness * 0.45)));
            skyRgb = lerp(skyRgb, cloudLit, alpha);
        }
    }

    if (sunScale > 0.0 && diskIntensity > 1e-4 && d.y > -0.02) {
        float cosR = clamp(sky.skyParams1.z, 0.99, 0.999995);
        float diskEdge = max((1.0 - cosR) * 0.35, 1e-6);
        float disk = smoothstep(cosR - diskEdge, cosR + diskEdge * 0.25, cosSun);
        float cloudAtten = 1.0 - saturate(cloudDensity * cloudOpacity * 0.92);
        skyRgb += sunColor * (disk * diskIntensity * cloudAtten * smoothstep(-0.02, 0.04, d.y));
    }

    // Lower-hemisphere ground bounce blend.
    if (d.y < 0.0) {
        float blendWidth = max(sky.skyParams2.w, 0.02);
        float gMix = smoothstep(0.0, blendWidth, -d.y);
        float3 groundCol = max(sky.skyParams4.rgb, float3(0.0)) * (0.25 + 0.75 * sunElev);
        skyRgb = lerp(horizonCol, groundCol, gMix);
    }

    return max(skyRgb * exposure, float3(0.0));
}

#endif

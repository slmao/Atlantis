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
};

struct WaterSurfacePush {
    float4x4 inverseRelativeProjection;
    float2 inverseExtent;
    uint firstInstance;
    uint flags;
};

[[vk::push_constant]]
ConstantBuffer<WaterSurfacePush> push;

[[vk::binding(1, 0)]]
Sampler2D<float4> sceneColor;

[[vk::binding(2, 0)]]
Sampler2D<float> depthImage;

[[vk::binding(9, 0)]]
StructuredBuffer<WaterSurfaceGpuRecord> waterRecordsVert;

[[vk::binding(10, 0)]]
StructuredBuffer<WaterSurfaceGpuRecord> waterRecordsFrag;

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

float ggxDistribution(float NoH, float alpha) {
    float a2 = alpha * alpha;
    float denom = NoH * NoH * (a2 - 1.0) + 1.0;
    return a2 / max(kWaterPi * denom * denom, 1e-5);
}

float schlickG1(float NoX, float k) {
    return NoX / max(NoX * (1.0 - k) + k, 1e-5);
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

    // Analytical 4-octave animated wave ripples and flowing surface normal.
    float waveScale = max(rec.waveParams.x, 0.01);
    float waveStrength = max(rec.waveParams.y, 0.0);
    float wavePhase = rec.lightingAndTime.z * rec.waveParams.z;
    float2 flowDir = rec.flowAndOptics.xy;
    float3 waveHG = evaluateWaveHeightAndGrad(input.worldPos.xz, waveScale, flowDir, wavePhase);

    // Gently damp wave slope right at the 0-depth shoreline contact for clean edge readability.
    float depthSlopeMask = saturate(waterDepth * 2.5 + 0.25);
    float3 baseUp = normalize(input.baseUp);
    float3 N = normalize(baseUp + float3(-waveHG.y, 0.0, -waveHG.z) * (waveStrength * depthSlopeMask));

    float3 V = normalize(camera.cameraWorldPosition - input.worldPos);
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
    float3 underwaterColor = lerp(waterBodyTint, tintedSeabed, transmittance);

    // Schlick Fresnel sky reflection (evaluating scene SH irradiance with clean fallback when SH is unset).
    float F0 = clamp(rec.flowAndOptics.w, 0.0, 1.0);
    float fresnel = F0 + (1.0 - F0) * pow(1.0 - NoV, 5.0);
    float3 R = reflect(-V, N);
    float3 shRefl = max(evaluateIrradianceSH(normalize(float3(R.x, max(R.y, 0.06), R.z))), float3(0.0, 0.0, 0.0)) / kWaterPi;
    float shMag = shRefl.r + shRefl.g + shRefl.b;
    float skyGrad = saturate(R.y * 0.85 + 0.15);
    float3 fallbackSky = lerp(float3(0.32, 0.42, 0.52), float3(0.14, 0.24, 0.38), skyGrad);
    float3 skyReflection = (shMag > 1e-4) ? (shRefl * 1.15) : fallbackSky;

    float3 surfaceRgb = lerp(underwaterColor, skyReflection, saturate(fresnel * 0.88));

    // Direct sun GGX specular sparkle + gentle diffuse scattering on wave crests.
    float roughness = clamp(rec.lightingAndTime.x, 0.02, 0.95);
    float sunSpecStrength = max(rec.lightingAndTime.y, 0.0);
    if (camera.directionalLightCount > 0u) {
        float3 L = normalize(-camera.directionalLights[0].direction);
        float NoL = max(dot(N, L), 0.0);
        if (NoL > 0.0) {
            float3 sunRad = camera.directionalLights[0].color * camera.directionalLights[0].intensity;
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

    // Lit foam color incorporates scene directional/ambient brightness softly so it never glows unnaturally at night.
    float3 foamBase = rec.foamColorAndIntensity.rgb;
    if (camera.directionalLightCount > 0u) {
        float3 L = normalize(-camera.directionalLights[0].direction);
        float foamLight = 0.45 + 0.55 * max(dot(baseUp, L), 0.0);
        foamBase *= lerp(float3(1.0, 1.0, 1.0), camera.directionalLights[0].color * foamLight, 0.35);
    }
    surfaceRgb = lerp(surfaceRgb, foamBase, foamMask);

    // Apply scene height/exponential fog matching deferred resolve.slang.
    if (camera.fog.density > 0.0) {
        float fog = heightFogAmount(input.worldPos);
        surfaceRgb = surfaceRgb * (1.0 - fog) + camera.fog.color * fog;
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

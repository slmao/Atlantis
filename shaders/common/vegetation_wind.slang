#ifndef ATLANTIS_VEGETATION_WIND_SLANG
#define ATLANTIS_VEGETATION_WIND_SLANG

// Spec 0289 / ADR 0326 D3: per-frame global vegetation wind parameters appended to CameraUniform.
// directionStrengthTime.z (strength) <= 0 disables wind globally.
struct VegetationWindData {
    float4 directionStrengthTime;  // {dirX, dirZ, strength, timeSeconds}
    float4 params;                 // {gustFrequency, gustSpatialScale, flutterStrength, heightScale}
};

// Shared vertex displacement evaluated identically by non-instanced PbrDirectLit, Deferred OpaqueRecords,
// instanced_geometry, and instanced_shadow so primary foliage and 4-cascade CSM shadows stay in lockstep.
float3 applyVegetationWindCore(float3 worldPos, float3 localPos, float3 rootWorld,
                               float4 windDirStrengthTime, float4 effWindParams,
                               float windAmplitude, float windHeightAnchor) {
    float strength = windDirStrengthTime.z;
    if (windAmplitude <= 0.0 || strength <= 0.0) {
        return worldPos;
    }
    float h = max(localPos.y - windHeightAnchor, 0.0);
    if (h <= 0.0) {
        return worldPos;
    }
    float heightScale = max(effWindParams.w, 1e-3);
    float normH = min(h / heightScale, 4.0);
    // Quadratic cantilever bend: strictly zero at root (localPos.y <= windHeightAnchor), smooth sway toward crown.
    float bendWeight = normH * normH;

    float2 windDir = windDirStrengthTime.xy;
    float dirLen = length(windDir);
    windDir = (dirLen > 1e-4) ? (windDir / dirLen) : float2(1.0, 0.0);
    float2 perpDir = float2(-windDir.y, windDir.x);

    float t = windDirStrengthTime.w;
    float effGustFreq = effWindParams.x;
    float gustSpatial = effWindParams.y;
    float flutterStrength = effWindParams.z;

    // Deterministic per-instance phase from root world XZ so batched foliage sways organically.
    float instancePhase = dot(rootWorld.xz, float2(0.73, 1.31));
    float gustWave = sin(dot(rootWorld.xz, windDir) * gustSpatial - t * effGustFreq + instancePhase);
    float secondaryWave = 0.35 * sin(dot(rootWorld.xz, perpDir) * (gustSpatial * 1.4) -
                                     t * (effGustFreq * 1.73) + instancePhase * 1.7);
    float mainSway = (0.55 + 0.45 * gustWave) * windAmplitude * strength * bendWeight;
    float crossSway = secondaryWave * windAmplitude * strength * bendWeight * 0.4;

    // High-frequency tip flutter for leaves and fronds.
    float flutterPhase = t * (effGustFreq * 3.7) + dot(worldPos, float3(1.7, 2.3, 1.3));
    float2 flutter = float2(sin(flutterPhase), cos(flutterPhase * 1.13)) *
                     (flutterStrength * windAmplitude * strength * min(normH, 2.0));

    float2 horizDisp = windDir * mainSway + perpDir * crossSway + flutter;
    // Subtle arc-length vertical dip so tall trunks bend instead of stretching vertically.
    float dispSq = dot(horizDisp, horizDisp);
    float vertDip = -min(dispSq / (2.0 * max(h, 0.5)), h * 0.15);

    return worldPos + float3(horizDisp.x, vertDip, horizDisp.y);
}

float3 applyVegetationWind(float3 worldPos, float3 localPos, float3 rootWorld,
                           VegetationWindData wind,
                           float windAmplitude, float windHeightAnchor, float windFrequency) {
    if (windAmplitude <= 0.0 || wind.directionStrengthTime.z <= 0.0) {
        return worldPos;
    }
    float4 effParams = float4(wind.params.x * max(windFrequency, 0.0), wind.params.y, wind.params.z, wind.params.w);
    return applyVegetationWindCore(worldPos, localPos, rootWorld, wind.directionStrengthTime, effParams,
                                   windAmplitude, windHeightAnchor);
}

#endif

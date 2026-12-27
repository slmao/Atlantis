#ifndef ATLANTIS_TERRAIN_SPLAT_ARRAY_SLANG
#define ATLANTIS_TERRAIN_SPLAT_ARRAY_SLANG

// Spec 0336 / ADR 0370: 8-layer Texture2DArray PBR terrain splatting with
// hardware-mipmapped SampleGrad, dual-scale rotated anti-tiling, and steep-slope triplanar.

struct TerrainSplatArrayPushConstants {
    float4x4 objectToWorld;
    // 8x IEEE-754 float16 layer tilings (lo16 = layer 2*i, hi16 = layer 2*i+1).
    uint4 layerTilingHalfPacked;
    // x: heightContrast [0.01..1.0], y: macroStrength [0..1], z: normalStrength [0..2], w: materialClass
    float4 splatParams;
    // x: antiTileStrength [0..1], y: slopeTriplanarStrength [0..1], z: slopeTriplanarThreshold [0.1..0.95], w: slopeLayerIndex
    float4 terrainFeatures;
    // x: metallicFactor, y: roughnessFactor, z: tilingMode (0=world_xz, 1=mesh_uv), w: layerCount (1..8)
    float4 pbrFactors;
};

struct TerrainSplatArraySurface {
    float3 baseColor;
    float metallic;
    float roughness;
    float3 normal;
    float ao;
};

float terrainArrayHash21(float2 p) {
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float terrainArrayValueNoise(float2 p) {
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    return lerp(lerp(terrainArrayHash21(i), terrainArrayHash21(i + float2(1.0, 0.0)), u.x),
                lerp(terrainArrayHash21(i + float2(0.0, 1.0)), terrainArrayHash21(i + float2(1.0, 1.0)), u.x), u.y);
}

// 37-degree rotation matrix for non-harmonic dual-scale anti-tiling breakup.
static const float kAntiTileCos = 0.79863551;
static const float kAntiTileSin = 0.60181502;
static const float kAntiTileScale = 0.61803399;

// Pure 32-bit IEEE-754 half decode avoids SPIR-V Capability Int16 on Vulkan 1.1 / lavapipe.
float terrainUnpackHalf(uint h) {
    uint signBit = (h & 0x8000u) << 16u;
    uint exp = (h >> 10u) & 0x1Fu;
    uint mant = h & 0x3FFu;
    if (exp == 0u) {
        if (mant == 0u) return asfloat(signBit);
        return (signBit != 0u ? -1.0 : 1.0) * float(mant) * exp2(-24.0);
    }
    if (exp == 31u) return asfloat(signBit | 0x7F800000u | (mant << 13u));
    return asfloat(signBit | ((exp + 112u) << 23u) | (mant << 13u));
}

float2 terrainRotateUv(float2 uv) {
    return float2(kAntiTileCos * uv.x - kAntiTileSin * uv.y, kAntiTileSin * uv.x + kAntiTileCos * uv.y);
}

float2 terrainUnrotateNormalXy(float2 nxy) {
    return float2(kAntiTileCos * nxy.x + kAntiTileSin * nxy.y, -kAntiTileSin * nxy.x + kAntiTileCos * nxy.y);
}

void terrainSampleArrayLayer(
    Sampler2DArray albedoHeightArray, Sampler2DArray normalArray, Sampler2DArray armArray, int layerIndex,
    float2 baseCoord, float2 dBaseDx, float2 dBaseDy, float tiling, float antiTileMix,
    out float3 outAlbedo, out float outHeight, out float3 outNormalTs, out float3 outArm) {
    float2 uvA = baseCoord * tiling;
    float2 dxA = dBaseDx * tiling;
    float2 dyA = dBaseDy * tiling;
    float layerF = float(layerIndex);

    float4 ahA = albedoHeightArray.SampleGrad(float3(uvA, layerF), dxA, dyA);
    float3 nA = normalArray.SampleGrad(float3(uvA, layerF), dxA, dyA).rgb * 2.0 - 1.0;
    float3 armA = armArray.SampleGrad(float3(uvA, layerF), dxA, dyA).rgb;

    if (antiTileMix > 1e-3) {
        float2 uvB = terrainRotateUv(uvA) * kAntiTileScale + float2(13.7, 29.3);
        float2 dxB = terrainRotateUv(dxA) * kAntiTileScale;
        float2 dyB = terrainRotateUv(dyA) * kAntiTileScale;
        float4 ahB = albedoHeightArray.SampleGrad(float3(uvB, layerF), dxB, dyB);
        float3 nB = normalArray.SampleGrad(float3(uvB, layerF), dxB, dyB).rgb * 2.0 - 1.0;
        nB.xy = terrainUnrotateNormalXy(nB.xy);
        float3 armB = armArray.SampleGrad(float3(uvB, layerF), dxB, dyB).rgb;

        ahA = lerp(ahA, ahB, antiTileMix);
        nA = lerp(nA, nB, antiTileMix);
        armA = lerp(armA, armB, antiTileMix);
    }

    outAlbedo = ahA.rgb;
    outHeight = ahA.a;
    outNormalTs = nA;
    outArm = armA;
}

TerrainSplatArraySurface evaluateTerrainSplatArraySurface(
    Sampler2D splatWeight0Sampler, Sampler2D splatWeight1Sampler, Sampler2D macroTintSampler,
    Sampler2DArray layerAlbedoHeightArray, Sampler2DArray layerNormalArray, Sampler2DArray layerArmArray,
    float2 meshUv, float3 worldPosition, float3 worldNormal, float3 worldTangent, float tangentHandedness,
    TerrainSplatArrayPushConstants params) {
    // Evaluate derivatives once in uniform control flow before weight-culled / slope-gated branches.
    bool useMeshUv = params.pbrFactors.z > 0.5;
    float2 baseCoord = useMeshUv ? meshUv : worldPosition.xz;
    float2 dBaseDx = ddx(baseCoord);
    float2 dBaseDy = ddy(baseCoord);
    float3 dWorldDx = ddx(worldPosition);
    float3 dWorldDy = ddy(worldPosition);

    // Clamp weight and macro UVs inside half-texel borders so Repeat sampler never wraps across edges.
    uint wW = 1u;
    uint wH = 1u;
    splatWeight0Sampler.GetDimensions(wW, wH);
    float2 wHalf = 0.5 / max(float2(wW, wH), float2(1.0));
    float2 weightUv = clamp(meshUv, wHalf, 1.0 - wHalf);

    uint mW = 1u;
    uint mH = 1u;
    macroTintSampler.GetDimensions(mW, mH);
    float2 mHalf = 0.5 / max(float2(mW, mH), float2(1.0));
    float2 macroUv = clamp(meshUv, mHalf, 1.0 - mHalf);

    int layerCount = clamp(int(params.pbrFactors.w + 0.5), 1, 8);
    float4 w0 = max(splatWeight0Sampler.Sample(weightUv), float4(0.0));
    float4 w1 = (layerCount > 4) ? max(splatWeight1Sampler.Sample(weightUv), float4(0.0)) : float4(0.0);

    float weights[8] = {w0.x, w0.y, w0.z, w0.w, w1.x, w1.y, w1.z, w1.w};
    float weightSum = 0.0;
    [unroll]
    for (int i = 0; i < 8; ++i) {
        if (i >= layerCount) weights[i] = 0.0;
        weightSum += weights[i];
    }
    if (weightSum > 1e-4) {
        float invSum = 1.0 / weightSum;
        [unroll]
        for (int i = 0; i < 8; ++i) weights[i] *= invSum;
    } else {
        weights[0] = 1.0;
    }

    float tilings[8] = {
        terrainUnpackHalf(params.layerTilingHalfPacked.x & 0xFFFFu), terrainUnpackHalf(params.layerTilingHalfPacked.x >> 16u),
        terrainUnpackHalf(params.layerTilingHalfPacked.y & 0xFFFFu), terrainUnpackHalf(params.layerTilingHalfPacked.y >> 16u),
        terrainUnpackHalf(params.layerTilingHalfPacked.z & 0xFFFFu), terrainUnpackHalf(params.layerTilingHalfPacked.z >> 16u),
        terrainUnpackHalf(params.layerTilingHalfPacked.w & 0xFFFFu), terrainUnpackHalf(params.layerTilingHalfPacked.w >> 16u),
    };

    float antiTileStrength = clamp(params.terrainFeatures.x, 0.0, 1.0);
    float antiTileMix = 0.0;
    if (antiTileStrength > 1e-3) {
        float n0 = terrainArrayValueNoise(baseCoord * 0.075);
        float n1 = terrainArrayValueNoise(baseCoord * 0.19 + float2(7.3, 11.1));
        antiTileMix = smoothstep(0.22, 0.78, n0 * 0.65 + n1 * 0.35) * antiTileStrength;
    }

    float3 layerAlbedo[8];
    float layerHeight[8];
    float3 layerNormalTs[8];
    float3 layerArm[8];

    float maxScore = -10.0;
    float scores[8];
    [unroll]
    for (int i = 0; i < 8; ++i) {
        layerAlbedo[i] = float3(0.0);
        layerHeight[i] = 0.0;
        layerNormalTs[i] = float3(0.0, 0.0, 1.0);
        layerArm[i] = float3(1.0, 0.85, 0.0);
        scores[i] = -10.0;
        if (i < layerCount && weights[i] > 1e-4) {
            terrainSampleArrayLayer(layerAlbedoHeightArray, layerNormalArray, layerArmArray, i, baseCoord, dBaseDx,
                                    dBaseDy, max(tilings[i], 1e-4), antiTileMix, layerAlbedo[i], layerHeight[i],
                                    layerNormalTs[i], layerArm[i]);
            scores[i] = weights[i] + layerHeight[i] * saturate(weights[i] * 2.0);
            maxScore = max(maxScore, scores[i]);
        }
    }

    // Boundary-safe 8-layer height blending (zero popping as weights[i] -> 0).
    float heightContrast = clamp(params.splatParams.x, 0.01, 1.0);
    float bw[8];
    float bwSum = 0.0;
    [unroll]
    for (int i = 0; i < 8; ++i) {
        bw[i] = (i < layerCount && weights[i] > 1e-4) ? max(scores[i] - (maxScore - heightContrast), 0.0) : 0.0;
        bwSum += bw[i];
    }

    float3 blendedAlbedo = float3(0.0);
    float3 blendedArm = float3(0.0);
    float3 blendedNormalTs = float3(0.0);
    if (bwSum > 1e-5) {
        float invBw = 1.0 / bwSum;
        [unroll]
        for (int i = 0; i < 8; ++i) {
            float k = bw[i] * invBw;
            blendedAlbedo += layerAlbedo[i] * k;
            blendedArm += layerArm[i] * k;
            blendedNormalTs += layerNormalTs[i] * k;
        }
    } else {
        [unroll]
        for (int i = 0; i < 8; ++i) {
            blendedAlbedo += layerAlbedo[i] * weights[i];
            blendedArm += layerArm[i] * weights[i];
            blendedNormalTs += layerNormalTs[i] * weights[i];
        }
    }

    float normalStrength = clamp(params.splatParams.z, 0.0, 2.0);
    blendedNormalTs.xy *= normalStrength;
    blendedNormalTs.z = max(blendedNormalTs.z, 1e-3);
    blendedNormalTs = normalize(blendedNormalTs);

    float3 nGeo = normalize(worldNormal);
    float3 T;
    float3 B;
    if (useMeshUv && dot(worldTangent, worldTangent) > 1e-8) {
        T = normalize(worldTangent - nGeo * dot(nGeo, worldTangent));
        B = cross(nGeo, T) * tangentHandedness;
    } else {
        float3 refT = abs(nGeo.x) < 0.99 ? float3(1.0, 0.0, 0.0) : float3(0.0, 0.0, 1.0);
        T = normalize(refT - nGeo * dot(nGeo, refT));
        B = normalize(cross(T, nGeo));
    }
    float3 worldN = normalize(blendedNormalTs.x * T + blendedNormalTs.y * B + blendedNormalTs.z * nGeo);

    // Steep-slope triplanar projection of slopeLayerIndex prevents stretching on banks/cliffs.
    float slopeStrength = clamp(params.terrainFeatures.y, 0.0, 1.0);
    float slopeThreshold = clamp(params.terrainFeatures.z, 0.1, 0.95);
    float slopeBand = min(max(slopeThreshold, 0.05), 0.25);
    float steepMask = smoothstep(0.0, 1.0, saturate((slopeThreshold - nGeo.y) / slopeBand));
    float triBlend = steepMask * slopeStrength;
    if (triBlend > 1e-3) {
        int slopeIdx = clamp(int(params.terrainFeatures.w + 0.5), 0, layerCount - 1);
        float sTile = max(tilings[slopeIdx], 1e-4);
        float sLayerF = float(slopeIdx);

        float2 sideW = pow(abs(nGeo.xz), float2(4.0, 4.0));
        float sideSum = max(sideW.x + sideW.y, 1e-5);
        float wX = sideW.x / sideSum;
        float wZ = sideW.y / sideSum;

        float2 uvX = worldPosition.zy * sTile;
        float2 uvZ = worldPosition.xy * sTile;
        float3 triAlbedo = float3(0.0);
        float3 triArm = float3(0.0);
        float3 triNormal = float3(0.0);

        if (wX > 1e-3) {
            float3 aX = layerAlbedoHeightArray.SampleGrad(float3(uvX, sLayerF), dWorldDx.zy * sTile, dWorldDy.zy * sTile).rgb;
            float3 nXTs = layerNormalArray.SampleGrad(float3(uvX, sLayerF), dWorldDx.zy * sTile, dWorldDy.zy * sTile).rgb * 2.0 - 1.0;
            nXTs.xy *= normalStrength;
            float3 armX = layerArmArray.SampleGrad(float3(uvX, sLayerF), dWorldDx.zy * sTile, dWorldDy.zy * sTile).rgb;
            float signX = nGeo.x >= 0.0 ? 1.0 : -1.0;
            float3 nXWorld = normalize(float3(nXTs.z * signX, nXTs.y, nXTs.x));
            triAlbedo += aX * wX;
            triArm += armX * wX;
            triNormal += nXWorld * wX;
        }
        if (wZ > 1e-3) {
            float3 aZ = layerAlbedoHeightArray.SampleGrad(float3(uvZ, sLayerF), dWorldDx.xy * sTile, dWorldDy.xy * sTile).rgb;
            float3 nZTs = layerNormalArray.SampleGrad(float3(uvZ, sLayerF), dWorldDx.xy * sTile, dWorldDy.xy * sTile).rgb * 2.0 - 1.0;
            nZTs.xy *= normalStrength;
            float3 armZ = layerArmArray.SampleGrad(float3(uvZ, sLayerF), dWorldDx.xy * sTile, dWorldDy.xy * sTile).rgb;
            float signZ = nGeo.z >= 0.0 ? 1.0 : -1.0;
            float3 nZWorld = normalize(float3(nZTs.x, nZTs.y, nZTs.z * signZ));
            triAlbedo += aZ * wZ;
            triArm += armZ * wZ;
            triNormal += nZWorld * wZ;
        }
        blendedAlbedo = lerp(blendedAlbedo, triAlbedo, triBlend);
        blendedArm = lerp(blendedArm, triArm, triBlend);
        worldN = normalize(lerp(worldN, normalize(triNormal + nGeo * 0.25), triBlend));
    }

    // Macro albedo tint (linear 0.5 = 1.0x identity) and macro AO (alpha channel).
    float macroStrength = clamp(params.splatParams.y, 0.0, 1.0);
    float4 macroSample = macroTintSampler.Sample(macroUv);
    float3 macroTint = lerp(float3(1.0), macroSample.rgb * 2.0, macroStrength);
    float macroAo = lerp(1.0, macroSample.a, macroStrength);

    TerrainSplatArraySurface result;
    result.baseColor = blendedAlbedo * macroTint;
    result.ao = clamp(blendedArm.r * macroAo, 0.0, 1.0);
    result.roughness = clamp(blendedArm.g * params.pbrFactors.y, 0.04, 1.0);
    result.metallic = clamp(blendedArm.b * params.pbrFactors.x, 0.0, 1.0);
    result.normal = worldN;
    return result;
}

#endif

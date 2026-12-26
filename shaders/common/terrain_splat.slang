#ifndef ATLANTIS_TERRAIN_SPLAT_SLANG
#define ATLANTIS_TERRAIN_SPLAT_SLANG

// Spec 0313 / ADR 0347: 4-layer PBR terrain splatting with mip-safe BC7-aligned
// 2x2 packed atlas sampling, boundary-safe height-based blending, and macro tint/AO.

struct TerrainSplatPushConstants {
    float4x4 objectToWorld;
    float4 layerTiling;
    // x: heightContrast [0.01..1.0], y: macroStrength [0..1], z: normalStrength [0..2], w: materialClass
    float4 splatParams;
    float4 baseColorFactor;
    // x: metallicFactor, y: roughnessFactor, z: tilingMode (0=world_xz, 1=mesh_uv), w: reserved
    float4 pbrFactors;
};

struct TerrainSplatSurface {
    float3 baseColor;
    float metallic;
    float roughness;
    float3 normal;
    float ao;
};

static const float2 kTerrainAtlasQuadOrigins[4] = {
    float2(0.0, 0.0),
    float2(0.5, 0.0),
    float2(0.0, 0.5),
    float2(0.5, 0.5),
};

float terrainComputeAtlasLod(float2 dBaseDx, float2 dBaseDy, float tiling, float quadSize, float maxTileLod) {
    float scale = tiling * quadSize;
    float2 dx = dBaseDx * scale;
    float2 dy = dBaseDy * scale;
    float rhoSq = max(dot(dx, dx), dot(dy, dy));
    float lod = 0.5 * log2(max(rhoSq, 1e-8));
    return clamp(lod, 0.0, maxTileLod);
}

float4 terrainSampleAtlasQuadrant(Sampler2D atlas, int layerIndex, float2 unwrappedUv, float quadSize, float lod) {
    float ceilLod = ceil(lod);
    float mipQuadTexels = max(4.0, quadSize * exp2(-ceilLod));
    float halfTexel = 0.5 / mipQuadTexels;
    float2 localUv = clamp(frac(unwrappedUv), halfTexel, 1.0 - halfTexel);
    float2 atlasUv = kTerrainAtlasQuadOrigins[layerIndex] + localUv * 0.5;
    return atlas.SampleLevel(atlasUv, lod);
}

TerrainSplatSurface evaluateTerrainSplatSurface(
    Sampler2D splatWeightSampler, Sampler2D macroTintSampler, Sampler2D layerAlbedoHeightAtlas,
    Sampler2D layerNormalAtlas, Sampler2D layerArmAtlas, float2 meshUv, float3 worldPosition, float3 worldNormal,
    float3 worldTangent, float tangentHandedness, TerrainSplatPushConstants params) {
    // Evaluate derivatives once in uniform control flow before per-layer weight culling.
    bool useMeshUv = params.pbrFactors.z > 0.5;
    float2 baseCoord = useMeshUv ? meshUv : worldPosition.xz;
    float2 dBaseDx = ddx(baseCoord);
    float2 dBaseDy = ddy(baseCoord);

    uint atlasW = 1u;
    uint atlasH = 1u;
    uint atlasMips = 1u;
    layerAlbedoHeightAtlas.GetDimensions(0, atlasW, atlasH, atlasMips);
    float quadSize = max(float(min(atlasW, atlasH)) * 0.5, 4.0);
    // Keep every sampled quadrant >= 4x4 texels (exact BC7 block alignment, zero cross-quadrant bleed).
    float maxTileLod = min(max(0.0, float(atlasMips) - 1.0), max(0.0, floor(log2(quadSize)) - 2.0));

    float4 rawWeights = max(splatWeightSampler.Sample(meshUv), float4(0.0));
    float weightSum = dot(rawWeights, float4(1.0));
    float4 w = weightSum > 1e-4 ? (rawWeights / weightSum) : float4(1.0, 0.0, 0.0, 0.0);

    float tilings[4] = {params.layerTiling.x, params.layerTiling.y, params.layerTiling.z, params.layerTiling.w};
    float weights[4] = {w.x, w.y, w.z, w.w};

    float3 layerAlbedo[4];
    float layerHeight[4];
    float3 layerNormalTs[4];
    float3 layerArm[4];

    [unroll]
    for (int i = 0; i < 4; ++i) {
        layerAlbedo[i] = float3(0.0);
        layerHeight[i] = 0.0;
        layerNormalTs[i] = float3(0.0, 0.0, 1.0);
        layerArm[i] = float3(1.0, 0.85, 0.0);
        if (weights[i] > 1e-4) {
            float2 layerUv = baseCoord * tilings[i];
            float lod = terrainComputeAtlasLod(dBaseDx, dBaseDy, tilings[i], quadSize, maxTileLod);
            float4 ah = terrainSampleAtlasQuadrant(layerAlbedoHeightAtlas, i, layerUv, quadSize, lod);
            float3 nTs = terrainSampleAtlasQuadrant(layerNormalAtlas, i, layerUv, quadSize, lod).rgb * 2.0 - 1.0;
            float3 arm = terrainSampleAtlasQuadrant(layerArmAtlas, i, layerUv, quadSize, lod).rgb;
            layerAlbedo[i] = ah.rgb;
            layerHeight[i] = ah.a;
            layerNormalTs[i] = nTs;
            layerArm[i] = arm;
        }
    }

    // Boundary-safe height-based blending (zero popping as w[i] -> 0).
    float4 hVec = float4(layerHeight[0], layerHeight[1], layerHeight[2], layerHeight[3]);
    float4 activeMask = step(1e-4, w);
    float4 score = (w + hVec * saturate(w * 2.0)) * activeMask + (activeMask - 1.0) * 10.0;
    float maxScore = max(max(score.x, score.y), max(score.z, score.w));
    float heightContrast = clamp(params.splatParams.x, 0.01, 1.0);
    float4 bw = max(score - (maxScore - heightContrast), float4(0.0)) * activeMask;
    float bwSum = dot(bw, float4(1.0));
    bw = bwSum > 1e-5 ? (bw / bwSum) : w;

    float3 blendedAlbedo = layerAlbedo[0] * bw.x + layerAlbedo[1] * bw.y + layerAlbedo[2] * bw.z +
                           layerAlbedo[3] * bw.w;
    float3 blendedArm = layerArm[0] * bw.x + layerArm[1] * bw.y + layerArm[2] * bw.z + layerArm[3] * bw.w;
    float3 blendedNormalTs = layerNormalTs[0] * bw.x + layerNormalTs[1] * bw.y + layerNormalTs[2] * bw.z +
                             layerNormalTs[3] * bw.w;
    float normalStrength = clamp(params.splatParams.z, 0.0, 2.0);
    blendedNormalTs.xy *= normalStrength;
    blendedNormalTs.z = max(blendedNormalTs.z, 1e-3);
    blendedNormalTs = normalize(blendedNormalTs);

    // Macro albedo tint (linear 0.5 = 1.0x identity) and macro AO (alpha channel).
    float macroStrength = clamp(params.splatParams.y, 0.0, 1.0);
    float4 macroSample = macroTintSampler.Sample(meshUv);
    float3 macroTint = lerp(float3(1.0), macroSample.rgb * 2.0, macroStrength);
    float macroAo = lerp(1.0, macroSample.a, macroStrength);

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

    TerrainSplatSurface result;
    result.baseColor = blendedAlbedo * macroTint * params.baseColorFactor.rgb;
    result.ao = clamp(blendedArm.r * macroAo, 0.0, 1.0);
    result.roughness = clamp(blendedArm.g * params.pbrFactors.y, 0.04, 1.0);
    result.metallic = clamp(blendedArm.b * params.pbrFactors.x, 0.0, 1.0);
    result.normal = normalize(blendedNormalTs.x * T + blendedNormalTs.y * B + blendedNormalTs.z * nGeo);
    return result;
}

#endif

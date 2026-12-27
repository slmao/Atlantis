// Spec 0341 / ADR 0375: Camera-snapped GPU compute scatter + frustum/distance culling into IndirectStorage.

#include "foliage_scatter_common.slang"

[[vk::binding(0, 0)]] ConstantBuffer<FoliageFieldUniformGpu> field;
[[vk::binding(1, 0)]] Sampler2D<float4> heightMaskMap;
[[vk::binding(2, 0)]] Sampler2D<float4> densityMap;
[[vk::binding(3, 0)]] Sampler2D<float4> groundAlbedoMap;
[[vk::binding(4, 0)]] RWStructuredBuffer<FoliageInstanceGpu> outInstances;
[[vk::binding(5, 0)]] RWByteAddressBuffer outIndirect;

uint foliageHashU32(uint x) {
    x ^= x >> 16u;
    x *= 0x7feb352du;
    x ^= x >> 15u;
    x *= 0x846ca68bu;
    x ^= x >> 16u;
    return x;
}

float foliageHash01(int2 cell, uint salt) {
    uint h = foliageHashU32(uint(cell.x) * 374761393u ^ uint(cell.y) * 668265263u ^ salt * 1442695041u);
    return float(h & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

// Manual 4-tap bilinear decode of 16-bit RG height avoids carry-wrap sawtooth (matches terrain_base_blend.slang).
float2 sampleFoliageHeightMask(float2 uv) {
    uint w = 1u;
    uint h = 1u;
    heightMaskMap.GetDimensions(w, h);
    float2 texel = uv * float2(w, h) - 0.5;
    int2 p0 = int2(floor(texel));
    float2 f = frac(texel);
    int2 maxP = int2(int(w) - 1, int(h) - 1);
    int2 c00 = clamp(p0, int2(0, 0), maxP);
    int2 c10 = clamp(p0 + int2(1, 0), int2(0, 0), maxP);
    int2 c01 = clamp(p0 + int2(0, 1), int2(0, 0), maxP);
    int2 c11 = clamp(p0 + int2(1, 1), int2(0, 0), maxP);

    float4 s00 = heightMaskMap.Load(int3(c00, 0));
    float4 s10 = heightMaskMap.Load(int3(c10, 0));
    float4 s01 = heightMaskMap.Load(int3(c01, 0));
    float4 s11 = heightMaskMap.Load(int3(c11, 0));

    float h00 = (s00.r * 65280.0 + s00.g * 255.0) / 65535.0;
    float h10 = (s10.r * 65280.0 + s10.g * 255.0) / 65535.0;
    float h01 = (s01.r * 65280.0 + s01.g * 255.0) / 65535.0;
    float h11 = (s11.r * 65280.0 + s11.g * 255.0) / 65535.0;

    float hNorm = lerp(lerp(h00, h10, f.x), lerp(h01, h11, f.x), f.y);
    float mask = lerp(lerp(s00.a, s10.a, f.x), lerp(s01.a, s11.a, f.x), f.y);
    return float2(hNorm, mask);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    uint gridSide = uint(field.heightAndGrid.w + 0.5) * 2u;
    if (tid.x == 0u && tid.y == 0u) {
        outIndirect.Store(0u, uint(field.originZAndLimits.w + 0.5));
    }
    if (tid.x >= gridSide || tid.y >= gridSide) return;

    int originX = int(round(field.cameraAndOriginX.w));
    int originZ = int(round(field.originZAndLimits.x));
    int2 cell = int2(originX + int(tid.x), originZ + int(tid.y));

    uint seed = uint(field.extraParams.x + 0.5);
    float jx = foliageHash01(cell, 11u + seed);
    float jz = foliageHash01(cell, 23u + seed);
    float spacing = max(field.heightAndGrid.z, 0.05);
    float2 worldXZ = (float2(cell) + float2(0.10 + 0.80 * jx, 0.10 + 0.80 * jz)) * spacing;

    float2 bMin = field.boundsMinMaxXZ.xy;
    float2 bMax = field.boundsMinMaxXZ.zw;
    if (worldXZ.x < bMin.x || worldXZ.x > bMax.x || worldXZ.y < bMin.y || worldXZ.y > bMax.y) return;

    float2 uv = (worldXZ - bMin) / max(bMax - bMin, float2(1e-4, 1e-4));
    float2 hm = sampleFoliageHeightMask(uv);
    if (hm.y <= 0.02) return;

    float4 dens = densityMap.SampleLevel(uv, 0.0);
    float gDens = max(field.originZAndLimits.z, 0.0);
    float w[4] = {
        dens.r * field.species[0].rangeAndWind.w * gDens * hm.y,
        dens.g * field.species[1].rangeAndWind.w * gDens * hm.y,
        dens.b * field.species[2].rangeAndWind.w * gDens * hm.y,
        dens.a * field.species[3].rangeAndWind.w * gDens * hm.y,
    };
    float totalW = w[0] + w[1] + w[2] + w[3];
    float spawnRoll = foliageHash01(cell, 37u + seed);
    if (totalW <= 0.01 || spawnRoll > min(totalW, 1.0)) return;

    // Probabilistic species selection proportional to each channel weight.
    float pick = foliageHash01(cell, 53u + seed) * totalW;
    int sIdx = 0;
    if (pick > w[0]) {
        pick -= w[0];
        sIdx = 1;
        if (pick > w[1]) {
            pick -= w[1];
            sIdx = 2;
            if (pick > w[2]) sIdx = 3;
        }
    }

    FoliageSpeciesGpu sp = field.species[sIdx];
    float worldY = lerp(field.heightAndGrid.x, field.heightAndGrid.y, hm.x);
    float3 worldPos = float3(worldXZ.x, worldY, worldXZ.y);

    float dist = length(worldPos - field.cameraAndOriginX.xyz);
    float maxDist = max(sp.rangeAndWind.x, 1.0);
    if (dist >= maxDist) return;

    float fadeStart = min(sp.sizeAndFade.w, maxDist * 0.98);
    float fadeScale = 1.0 - smoothstep(fadeStart, maxDist, dist);
    if (fadeScale <= 0.02) return;

    float hRand = foliageHash01(cell, 71u + seed);
    float tuftHeight = lerp(sp.sizeAndFade.y, sp.sizeAndFade.z, hRand) * fadeScale;
    float tuftWidth = sp.sizeAndFade.x * (0.82 + 0.36 * foliageHash01(cell, 89u + seed)) * lerp(0.65, 1.0, fadeScale);

    // Conservative frustum clip check with margin for tall swaying reeds.
    float4 clipPos = mul(field.viewProj, float4(worldPos + float3(0.0, tuftHeight * 0.5, 0.0), 1.0));
    if (clipPos.w <= 0.05) return;
    float3 ndc = clipPos.xyz / clipPos.w;
    if (abs(ndc.x) > 1.22 || abs(ndc.y) > 1.28 || ndc.z < -0.15 || ndc.z > 1.02) return;

    uint maxInst = uint(field.originZAndLimits.y + 0.5);
    uint slot = 0u;
    outIndirect.InterlockedAdd(4u, 1u, slot);
    if (slot >= maxInst) {
        outIndirect.InterlockedMin(4u, maxInst);
        return;
    }

    float3 groundRgb = groundAlbedoMap.SampleLevel(uv, 0.0).rgb;
    float rootBlend = saturate(sp.rangeAndWind.z);
    float tintJitter = 0.86 + 0.28 * foliageHash01(cell, 107u + seed);
    float3 rootRgb = lerp(sp.baseColorAndStyle.rgb, groundRgb, rootBlend) * tintJitter;
    float3 tipRgb = lerp(sp.tipColorAndRoughness.rgb, groundRgb * 1.18, rootBlend * 0.32) * tintJitter;

    uint wEnc = uint(clamp(tuftWidth * 10000.0, 1.0, 65535.0));
    uint hEnc = uint(clamp(tuftHeight * 10000.0, 1.0, 65535.0));
    uint styleBits = uint(clamp(sp.baseColorAndStyle.a + 0.5, 0.0, 3.0)) & 3u;
    uint roughBits = uint(clamp(sp.tipColorAndRoughness.a, 0.05, 1.0) * 255.0 + 0.5) & 0xFFu;
    uint phaseBits = uint(foliageHash01(cell, 131u + seed) * 255.0 + 0.5) & 0xFFu;
    uint fadeBits = uint(saturate(fadeScale) * 255.0 + 0.5) & 0xFFu;
    uint leanBits = uint(foliageHash01(cell, 151u + seed) * 63.0 + 0.5) & 0x3Fu;

    FoliageInstanceGpu inst;
    inst.worldPos = worldPos;
    inst.yaw = foliageHash01(cell, 173u + seed) * 6.2831853;
    inst.sizePacked = wEnc | (hEnc << 16u);
    inst.rootColorRgba8 = foliagePackUnorm8x4(float4(rootRgb, 1.0));
    inst.tipColorRgba8 = foliagePackUnorm8x4(float4(tipRgb, saturate(sp.rangeAndWind.y * 0.5)));
    inst.styleMetaPacked =
        styleBits | (roughBits << 2u) | (phaseBits << 10u) | (fadeBits << 18u) | (leanBits << 26u);
    outInstances[slot] = inst;
}

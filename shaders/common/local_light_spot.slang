#ifndef ATLANTIS_LOCAL_LIGHT_SPOT_SLANG
#define ATLANTIS_LOCAL_LIGHT_SPOT_SLANG

// Spec 0289 / ADR 0326 D1: per-light spot-cone parameters matching pointLights[64].
// packedCones == 0u selects the unmodified omnidirectional point-light branch (1.0).
// Otherwise: low 16 bits = IEEE-754 f16 cosOuter, high 16 bits = IEEE-754 f16 invCosSpan.
struct SpotConeGpu {
    float3 direction;
    uint packedCones;
};

// Pure 32-bit IEEE-754 binary16 -> binary32 decode (avoids SPIR-V Int16/Float16 capabilities).
float unpackHalf16ToFloat(uint h) {
    uint sign = (h & 0x8000u) << 16u;
    uint exp = (h >> 10u) & 0x1Fu;
    uint mant = h & 0x03FFu;
    if (exp == 0u) {
        if (mant == 0u) {
            return asfloat(sign);
        }
        float sub = float(mant) * 5.9604644775390625e-8;  // 2^-24
        return (sign != 0u) ? -sub : sub;
    }
    return asfloat(sign | ((exp + 112u) << 23u) | (mant << 13u));
}

float evaluateSpotAttenuation(SpotConeGpu spot, float3 surfaceToLightDir) {
    if (spot.packedCones == 0u) {
        return 1.0;
    }
    float cosOuter = unpackHalf16ToFloat(spot.packedCones & 0xFFFFu);
    float invCosSpan = unpackHalf16ToFloat((spot.packedCones >> 16u) & 0xFFFFu);
    float cosTheta = dot(-surfaceToLightDir, spot.direction);
    float t = saturate((cosTheta - cosOuter) * invCosSpan);
    return smoothstep(0.0, 1.0, t);
}

#endif

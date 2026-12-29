#ifndef ATLANTIS_DECAL_SHAPES_SLANG
#define ATLANTIS_DECAL_SHAPES_SLANG

// Shared analytical SDF shape evaluator for projected_decal (Spec 0274) and deferred PBR decals (Spec 0352).
// Must be evaluated before any non-uniform discard so fwidth() derivatives remain well-defined.
static const float kDecalTwoPi = 6.28318530718;

float evaluateAnalyticalDecalShape(float2 localXZ, float4 sp) {
    uint kind = (uint)(sp.x + 0.5);
    if (kind == 0u) {
        // Quad / TexturedQuad: soft 1-pixel edge anti-aliasing at box XZ boundary.
        float2 edgeDist = 0.5 - abs(localXZ);
        float d = min(edgeDist.x, edgeDist.y);
        float aa = max(fwidth(d), 1e-4);
        return saturate(d / aa);
    }

    if (kind == 1u || kind == 2u) {
        // Ring (1) or DashedRing (2): outer radius 0.5, inner radius sp.y in [0, 0.495].
        float r = length(localXZ);
        float aa = max(fwidth(r), 1e-4);
        float innerR = clamp(sp.y, 0.0, 0.495);
        float outerMask = 1.0 - smoothstep(0.5 - aa, 0.5, r);
        float innerMask = (innerR > 1e-4) ? smoothstep(innerR - aa, innerR, r) : 1.0;
        float coverage = outerMask * innerMask;
        if (kind == 2u) {
            float dashCount = max(sp.z, 1.0);
            float phase = sp.w;
            float angle = atan2(localXZ.y, localXZ.x);
            float u = frac(angle / kDecalTwoPi * dashCount + phase);
            float du = max(fwidth(angle / kDecalTwoPi * dashCount), 1e-4);
            float duty = 0.58;
            float rise = smoothstep(0.0, min(du, 0.12), u);
            float fall = 1.0 - smoothstep(duty - min(du, 0.12), duty, u);
            coverage *= rise * fall;
        }
        return saturate(coverage);
    }

    if (kind == 3u) {
        // SoftDisc: smooth radial falloff from center (0) to radius 0.5.
        float r = saturate(length(localXZ) * 2.0);
        float falloff = max(sp.y, 0.25);
        return pow(saturate(1.0 - r * r), falloff);
    }

    if (kind == 4u) {
        // DashedStrip: stripe along local +X (length [-0.5, 0.5]) with anti-aliased side edges (Z) and dashes (X).
        float edgeZ = 0.5 - abs(localXZ.y);
        float aaZ = max(fwidth(edgeZ), 1e-4);
        float sideMask = saturate(edgeZ / aaZ);

        float repeat = max(sp.y, 1.0);
        float duty = clamp(sp.z, 0.05, 1.0);
        float phase = sp.w;
        float coordX = (localXZ.x + 0.5) * repeat + phase;
        float u = frac(coordX);
        float du = max(fwidth(coordX), 1e-4);
        float endFade = saturate((0.5 - abs(localXZ.x)) / max(fwidth(localXZ.x), 1e-4));
        if (duty >= 0.995) {
            return saturate(sideMask * endFade);
        }
        float rise = smoothstep(0.0, min(du, 0.12), u);
        float fall = 1.0 - smoothstep(duty - min(du, 0.12), duty, u);
        return saturate(sideMask * endFade * rise * fall);
    }

    return 0.0;
}

#endif

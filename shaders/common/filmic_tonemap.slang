// Spec 0342 / ADR 0376: Filmic tone mapping (Reinhard, ACES Fitted, AgX) and analytical color grading.

static const float3 kRec709Luma = float3(0.2126, 0.7152, 0.0722);
static const float kLog2MidGrey = -2.4739312;  // log2(0.18)

float3 applyWhiteBalance(float3 rgb, float temperature, float tint) {
    if (abs(temperature) < 1e-5 && abs(tint) < 1e-5) {
        return rgb;
    }
    float t1 = temperature * 0.65;
    float t2 = tint * 0.65;
    float x = 0.31271 - t1 * (t1 < 0.0 ? 0.1 : 0.05);
    float y = 2.87 * x - 3.0 * x * x - 0.27509507 + t2 * 0.05;
    float X = x / max(y, 1e-4);
    float Z = (1.0 - x - y) / max(y, 1e-4);

    // CAT02 / Bradford-style LMS white-point ratio relative to D65.
    static const float3 w1 = float3(0.949237, 1.03542, 1.08728);
    float3 w2 = float3(
        0.7328 * X + 0.4296 - 0.1624 * Z,
       -0.7036 * X + 1.6975 + 0.0061 * Z,
        0.0030 * X + 0.0136 + 0.9834 * Z
    );
    float3 balance = w1 / max(w2, float3(1e-4));

    // Linear Rec.709 -> LMS -> scale -> Linear Rec.709.
    float3 lms = float3(
        dot(float3(0.390405, 0.549941, 0.00892632), rgb),
        dot(float3(0.0708416, 0.963172, 0.00135775), rgb),
        dot(float3(0.0231082, 0.128021, 0.936245), rgb)
    ) * balance;
    return max(float3(
        dot(float3( 2.85847,  -1.62879,  -0.024891), lms),
        dot(float3(-0.210182,  1.15820,   0.000324281), lms),
        dot(float3(-0.041812, -0.118169,  1.06867), lms)
    ), float3(0.0));
}

float3 applyLinearContrast(float3 rgb, float contrast) {
    if (abs(contrast - 1.0) < 1e-5) {
        return rgb;
    }
    float3 safe = max(rgb, float3(1e-5));
    float3 graded = exp2((log2(safe) - kLog2MidGrey) * contrast + kLog2MidGrey);
    return select(rgb <= float3(0.0), float3(0.0), max(graded, float3(0.0)));
}

float3 tonemapReinhard(float3 c) {
    return c / (float3(1.0) + c);
}

// Stephen Hill Rec.709 ACES RRT+ODT fitted approximation (outputs display-linear [0, 1]).
float3 tonemapAcesFitted(float3 c) {
    float3 v = float3(
        dot(float3(0.59719, 0.35458, 0.04823), c),
        dot(float3(0.07600, 0.90834, 0.01566), c),
        dot(float3(0.02840, 0.13383, 0.83777), c)
    );
    float3 a = v * (v + 0.0245786) - 0.000090537;
    float3 b = v * (0.983729 * v + 0.4329510) + 0.238081;
    v = a / b;
    return saturate(float3(
        dot(float3( 1.60475, -0.53108, -0.07367), v),
        dot(float3(-0.10208,  1.10813, -0.00605), v),
        dot(float3(-0.00327, -0.07276,  1.07602), v)
    ));
}

// Troy Sobotka / Benjamin Wrensch AgX Rec.709 (converted to display-linear [0, 1]).
float3 tonemapAgx(float3 c, float punchy) {
    float3 v = float3(
        dot(float3(0.842479062253094,  0.0784335999999992, 0.0792237451477643), c),
        dot(float3(0.0423282422610123, 0.878468636469772,  0.0791661274605434), c),
        dot(float3(0.0423756549057051, 0.0784336,          0.879142973793104), c)
    );
    static const float kMinEv = -12.47393;
    static const float kMaxEv = 4.026069;
    v = (clamp(log2(max(v, float3(1e-10))), kMinEv, kMaxEv) - kMinEv) / (kMaxEv - kMinEv);
    float3 x2 = v * v;
    float3 x4 = x2 * x2;
    v = 15.5 * x4 * x2 - 40.14 * x4 * v + 31.96 * x4 - 6.868 * x2 * v + 0.4298 * x2 + 0.1191 * v - 0.00232;
    if (punchy > 1e-5) {
        float3 p = pow(max(v, float3(0.0)), float3(1.35));
        float luma = dot(p, kRec709Luma);
        p = lerp(float3(luma), p, 1.4);
        v = lerp(v, p, saturate(punchy));
    }
    v = saturate(float3(
        dot(float3( 1.19687900512017,  -0.0980208811401368, -0.0990297440797205), v),
        dot(float3(-0.0528968517574562, 1.15190312990417,   -0.0989611768448433), v),
        dot(float3(-0.0529716355144438,-0.0980434501171241,  1.15107367264116), v)
    ));
    // AgX sigmoid embeds sRGB ~2.2 OETF; linearize so downstream LUT / hardware sRGB encode once.
    return pow(v, float3(2.2));
}

float3 applyToneMapOperator(float3 c, uint mode, float agxPunchy) {
    if (mode == 1u) {
        return tonemapAcesFitted(c);
    }
    if (mode == 2u) {
        return tonemapAgx(c, agxPunchy);
    }
    return tonemapReinhard(c);
}

float3 applyPostTonemapGrade(float3 rgb, float saturation, float3 lift, float3 invGamma, float3 gain) {
    float luma = dot(rgb, kRec709Luma);
    float3 sat = max(lerp(float3(luma), rgb, saturation), float3(0.0));
    float3 lifted = saturate(sat * gain + lift * (float3(1.0) - sat));
    return saturate(pow(max(lifted, float3(0.0)), invGamma));
}

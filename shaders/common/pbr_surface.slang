#ifndef ATLANTIS_PBR_SURFACE_SLANG
#define ATLANTIS_PBR_SURFACE_SLANG

static const float kPi = 3.14159265358979323846;
static const float kMinAlpha = 1e-3;
static const float kMinDot = 1e-4;

// The material entry owns texture sampling, coverage and lobe selection.
// These values stay in shader precision until the caller writes its output.
struct PbrSurface {
    float3 baseColor;
    float coverageAlpha;
    float metallic;
    float roughness;
    float3 normal;
    float materialVisibility;
    float3 emissive;
};

float4 evaluatePbrBaseColor(float4 linearTexel, float4 factor) {
    return float4(linearTexel.rgb * factor.rgb, linearTexel.a * factor.a);
}

float2 evaluatePbrFactors(float metallic, float roughness) {
    return float2(clamp(metallic, 0.0, 1.0), clamp(roughness, 0.0, 1.0));
}

float3 evaluatePbrNormal(float3 tangentSpaceNormal, float3 tangent, float3 bitangent, float3 geometricNormal) {
    return normalize(tangentSpaceNormal.x * tangent + tangentSpaceNormal.y * bitangent +
                     tangentSpaceNormal.z * geometricNormal);
}

float3 evaluatePbrEmission(float3 factor, float3 linearTexel) {
    return factor * linearTexel;
}

float3 evaluatePbrDirect(PbrSurface surface, float3 view, float3 light, float normalDotLight,
                        float alpha, float3 f0, float3 diffuseColor) {
    float normalDotView = max(dot(surface.normal, view), kMinDot);
    float3 halfway = normalize(light + view);
    float normalDotHalfway = max(dot(surface.normal, halfway), 0.0);
    float viewDotHalfway = max(dot(view, halfway), 0.0);

    float distribution = (alpha * alpha) /
        (kPi * pow(normalDotHalfway * normalDotHalfway * (alpha * alpha - 1.0) + 1.0, 2.0));
    // Use the direct-light remap of perceptual roughness.
    float k = (surface.roughness + 1.0) * (surface.roughness + 1.0) / 8.0;
    float visibilityView = normalDotView / (normalDotView * (1.0 - k) + k);
    float visibilityLight = normalDotLight / (normalDotLight * (1.0 - k) + k);
    float geometry = visibilityView * visibilityLight;
    float3 fresnel = f0 + (float3(1.0, 1.0, 1.0) - f0) * pow(1.0 - viewDotHalfway, 5.0);
    float3 specular = (distribution * geometry * fresnel) / max(4.0 * normalDotView * normalDotLight, kMinDot);
    float3 diffuseWeight = (float3(1.0, 1.0, 1.0) - fresnel) * (1.0 - surface.metallic);
    return diffuseWeight * diffuseColor / kPi + specular;
}

#endif

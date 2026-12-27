#ifndef ATLANTIS_PBR_SURFACE_SLANG
#define ATLANTIS_PBR_SURFACE_SLANG

#include "aerial_fog.slang"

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

float3 evaluatePbrSpecularEnergyCompensation(float3 f0, float2 dfg) {
    return float3(1.0, 1.0, 1.0) + f0 * (1.0 / max(dfg.x + dfg.y, kMinDot) - 1.0);
}

float3 evaluatePbrSpecularAlbedo(float3 f0, float2 dfg, float3 energyCompensation) {
    return (f0 * dfg.x + dfg.y) * energyCompensation;
}

float3 evaluatePbrDiffuseIblWeight(float3 specularAlbedo, float metallic) {
    return max(float3(1.0, 1.0, 1.0) - specularAlbedo, float3(0.0, 0.0, 0.0)) * (1.0 - metallic);
}

// Frostbite/HDRP NdotV-aware specular dominant direction (ADR 0277 D3).
float3 evaluatePbrSpecularDominantDirection(float3 normal, float3 view, float roughness) {
    float3 reflection = reflect(-view, normal);
    float ndotv = clamp(dot(normal, view), 0.0, 1.0);
    float r2 = roughness * roughness;
    float a = 1.0 - r2;
    float s = sqrt(max(a, 0.0));
    float lerpFactor = (s + r2) * clamp(a * a + a * ndotv * ndotv, 0.0, 1.0);
    return normalize(lerp(normal, reflection, lerpFactor));
}

// Exact inverse of .aenv v3 MipmapLevelToPerceptualRoughness (ADR 0277 D2/D3).
float evaluatePbrEnvironmentMipLevel(float roughness, float maxMipLevel) {
    float r = clamp(roughness, 0.0, 1.0);
    return r * (1.7 - 0.7 * r) * maxMipLevel;
}

float evaluatePbrSpecularOcclusion(float normalDotView, float aoVisibility, float roughness) {
    return clamp(pow(max(normalDotView + aoVisibility, kMinDot), exp2(-16.0 * roughness - 1.0)) - 1.0 + aoVisibility,
                 0.0, 1.0);
}

// Jimenez (2016) cubic multi-bounce diffuse AO approximation (ADR 0255 D2).
float3 evaluatePbrMultiBounceAo(float aoVisibility, float3 baseColor) {
    float3 a =  2.0404 * baseColor - 0.3324;
    float3 b = -4.7951 * baseColor + 0.6417;
    float3 c =  2.7552 * baseColor + 0.6903;
    float3 x = float3(aoVisibility, aoVisibility, aoVisibility);
    return clamp(max(x, ((x * a + b) * x + c) * x), float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0));
}

struct PbrDirectTerms {
    float3 diffuse;
    float3 specular;
};

// Height-correlated Smith-GGX direct BRDF split into diffuse and specular terms (ADR 0253 D1; ADR 0258 D2).
PbrDirectTerms evaluatePbrDirectSplit(PbrSurface surface, float3 view, float3 light, float normalDotLight,
                                      float alpha, float3 f0, float3 diffuseColor,
                                      float3 specularEnergyCompensation) {
    float normalDotView = max(dot(surface.normal, view), kMinDot);
    float3 halfway = normalize(light + view);
    float normalDotHalfway = max(dot(surface.normal, halfway), 0.0);
    float viewDotHalfway = max(dot(view, halfway), 0.0);

    float a2 = alpha * alpha;
    float denomD = normalDotHalfway * normalDotHalfway * (a2 - 1.0) + 1.0;
    float distribution = a2 / (kPi * denomD * denomD);
    float ggxV = normalDotLight * sqrt(normalDotView * normalDotView * (1.0 - a2) + a2);
    float ggxL = normalDotView * sqrt(normalDotLight * normalDotLight * (1.0 - a2) + a2);
    float visibility = 0.5 / max(ggxV + ggxL, kMinDot);
    float3 fresnel = f0 + (float3(1.0, 1.0, 1.0) - f0) * pow(clamp(1.0 - viewDotHalfway, 0.0, 1.0), 5.0);
    float3 specular = distribution * visibility * fresnel * specularEnergyCompensation;
    // Energy-normalized Burley DisneyDiffuse (1 / 1.03571); diffuseColor already carries (1 - metallic) (ADR 0277 D1).
    float lightDotView = dot(light, view);
    float fd90 = 0.5 + surface.roughness * (1.0 + lightDotView);
    float lightScatter = 1.0 + (fd90 - 1.0) * pow(clamp(1.0 - normalDotLight, 0.0, 1.0), 5.0);
    float viewScatter = 1.0 + (fd90 - 1.0) * pow(clamp(1.0 - normalDotView, 0.0, 1.0), 5.0);
    PbrDirectTerms terms;
    terms.diffuse = diffuseColor * ((lightScatter * viewScatter) / (1.03571 * kPi));
    terms.specular = specular;
    return terms;
}

float3 evaluatePbrDirect(PbrSurface surface, float3 view, float3 light, float normalDotLight,
                         float alpha, float3 f0, float3 diffuseColor, float3 specularEnergyCompensation) {
    PbrDirectTerms terms =
        evaluatePbrDirectSplit(surface, view, light, normalDotLight, alpha, f0, diffuseColor,
                               specularEnergyCompensation);
    return terms.diffuse + terms.specular;
}

#endif

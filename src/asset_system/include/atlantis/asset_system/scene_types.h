#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>

#include <bit>
#include <cmath>
#include <cstdint>
#include <optional>

namespace atlantis::asset_system {

// Plan 0015 Section D2 / ADR-0053: plain, flat, Atlantis::AssetSystem-
// owned DTOs -- never atlantis::world's own Transform/Camera/Renderable.
// Naming one of those here would give Atlantis::AssetSystem a
// compile-time dependency on Atlantis::World, closing the dependency
// cycle ADR-0052's own Decision exists to avoid (World already depends
// on AssetSystem for AssetId). The real conversion into a real
// world::Transform/Camera/Renderable happens exactly once, inside
// World::fromValidatedSceneData() (src/world/), the one place in this
// pipeline permitted to know both shapes.

struct DecodedTransform {
  float positionX = 0.0f, positionY = 0.0f, positionZ = 0.0f;
  float eulerXRadians = 0.0f, eulerYRadians = 0.0f, eulerZRadians = 0.0f;
  float scaleX = 1.0f, scaleY = 1.0f, scaleZ = 1.0f;
};

// Plan 0043 P3 (Spec 0043 R6-R8, ADR-0091 Decision 4): the camera
// node's optional fog group. The defaults are the "no group" value --
// density 0 means fog off. Flat colour fields, the DecodedLight
// convention.
struct DecodedCameraFog {
  float colorR = 1.0f, colorG = 1.0f, colorB = 1.0f;
  float density = 0.0f;
  float height = 0.0f;
  float heightFalloff = 0.0f;
  float maxOpacity = 1.0f;
};

// Plan 0044 P3 (Spec 0044 R4, ADR-0092 Decision 4): the camera node's
// optional bloom group. strength 0 (the default) means bloom off; the
// default threshold is inert while strength is 0, and is Filament's knee.
struct DecodedCameraBloom {
  float strength = 0.0f;
  float threshold = 1.0f;
};

struct DecodedCameraShadowGrade {
  bool enabled = false;
  float strength = 0.0f;
  float lower = 0.030f;
  float upper = 0.110f;

  [[nodiscard]] bool isDefault() const noexcept {
    const DecodedCameraShadowGrade defaults{};
    return !enabled && std::bit_cast<std::uint32_t>(strength) == 0 &&
           lower == defaults.lower && upper == defaults.upper;
  }
};

[[nodiscard]] inline bool isValidCameraShadowGrade(const DecodedCameraShadowGrade& grade) noexcept {
  return std::isfinite(grade.strength) && grade.strength >= 0.0f && grade.strength <= 1.0f &&
         std::isfinite(grade.lower) && std::isfinite(grade.upper) &&
         grade.lower >= 0.0f && grade.lower < grade.upper && grade.upper <= 1.0f;
}

struct DecodedCameraDepthOfField {
  bool enabled = false;
  float focusDistance = 6.0f;
  float farTransition = 0.15f;
  float farBlurRadius = 1.32f;

  [[nodiscard]] bool isDefault() const noexcept {
    const DecodedCameraDepthOfField defaults{};
    return !enabled && focusDistance == defaults.focusDistance &&
           farTransition == defaults.farTransition && farBlurRadius == defaults.farBlurRadius;
  }

  [[nodiscard]] bool isValid() const noexcept {
    return focusDistance >= 0.10f && focusDistance <= 1000.0f &&
           farTransition >= 0.001f && farTransition <= 2.0f &&
           farBlurRadius >= 0.0f && farBlurRadius <= 2.0f;
  }
};

struct DecodedCameraLens {
  float vignetteIntensity = 0.0f;
  float vignetteSmoothness = 0.2f;
  float vignetteRoundness = 1.0f;
  bool vignetteRounded = false;
  float chromaticAberrationIntensity = 0.0f;

  [[nodiscard]] bool isVignetteDefault() const noexcept {
    const DecodedCameraLens defaults{};
    return std::bit_cast<std::uint32_t>(vignetteIntensity) == 0 &&
           std::bit_cast<std::uint32_t>(vignetteSmoothness) == std::bit_cast<std::uint32_t>(defaults.vignetteSmoothness) &&
           std::bit_cast<std::uint32_t>(vignetteRoundness) == std::bit_cast<std::uint32_t>(defaults.vignetteRoundness) &&
           vignetteRounded == defaults.vignetteRounded;
  }

  [[nodiscard]] bool isChromaticAberrationDefault() const noexcept {
    return std::bit_cast<std::uint32_t>(chromaticAberrationIntensity) == 0;
  }

  [[nodiscard]] bool isDefault() const noexcept {
    return isVignetteDefault() && isChromaticAberrationDefault();
  }

  [[nodiscard]] bool isVignetteValid() const noexcept {
    return std::isfinite(vignetteIntensity) && vignetteIntensity >= 0.0f && vignetteIntensity <= 1.0f &&
           std::isfinite(vignetteSmoothness) && vignetteSmoothness > 0.0f && vignetteSmoothness <= 1.0f &&
           std::isfinite(vignetteRoundness) && vignetteRoundness >= 0.0f && vignetteRoundness <= 1.0f;
  }

  [[nodiscard]] bool isChromaticAberrationValid() const noexcept {
    return std::isfinite(chromaticAberrationIntensity) && chromaticAberrationIntensity >= 0.0f &&
           chromaticAberrationIntensity <= 1.0f;
  }

  [[nodiscard]] bool isValid() const noexcept {
    return isVignetteValid() && isChromaticAberrationValid();
  }
};

struct DecodedCameraAmbientOcclusion {
  float intensity = 1.0f;
  float radius = 2.5f;
  float maxRadiusPixels = 80.0f;

  [[nodiscard]] bool isDefault() const noexcept {
    const DecodedCameraAmbientOcclusion defaults{};
    return std::bit_cast<std::uint32_t>(intensity) == std::bit_cast<std::uint32_t>(defaults.intensity) &&
           std::bit_cast<std::uint32_t>(radius) == std::bit_cast<std::uint32_t>(defaults.radius) &&
           std::bit_cast<std::uint32_t>(maxRadiusPixels) == std::bit_cast<std::uint32_t>(defaults.maxRadiusPixels);
  }

  [[nodiscard]] bool isValid() const noexcept {
    return std::isfinite(intensity) && intensity > 0.0f && intensity <= 4.0f &&
           std::isfinite(radius) && radius >= 0.25f && radius <= 16.0f &&
           std::isfinite(maxRadiusPixels) && maxRadiusPixels >= 16.0f && maxRadiusPixels <= 256.0f;
  }
};

struct DecodedCamera {
  float fovYRadians = 0.0f;
  float nearZ = 0.0f;
  float farZ = 0.0f;
  float exposureCompensationEv = 0.0f;
  DecodedCameraFog fog;      // Plan 0043: trailing, so positional inits above stay valid
  DecodedCameraBloom bloom;  // Plan 0044: trailing, likewise
  DecodedCameraShadowGrade shadowGrade;
  bool ambientOcclusion = false;
  bool temporalAntialiasing = false;
  bool screenSpaceDiffuseGi = false;
  std::optional<AssetGuid> lookLutAsset;
  float lookLutStrength = 0.0f;
  DecodedCameraDepthOfField depthOfField;
  DecodedCameraLens lens;
  DecodedCameraAmbientOcclusion ambientOcclusionParams;

  [[nodiscard]] bool hasLookLutSettings() const noexcept {
    return lookLutAsset.has_value() || std::bit_cast<std::uint32_t>(lookLutStrength) != 0;
  }
  [[nodiscard]] bool validLookLutStrength() const noexcept {
    return std::isfinite(lookLutStrength) && lookLutStrength >= 0.0f && lookLutStrength <= 1.0f;
  }
};

// Plan 0043 P2 (Spec 0043 R8): the fog group's value domain, checked at
// cook time and again on decode (both reuse NonFiniteValue, the
// exposure precedent). Density and falloff are finite and >= 0, height
// is finite, maxOpacity is in [0, 1], colour is finite and in
// [0, kFogColorMax] -- HDR, the emissive precedent (ruling Q7).
inline constexpr float kFogColorMax = 65504.0f;

// Plan 0044 P2 (Spec 0044 R5): checked beside isValidCameraFog(), at cook
// time and again on decode, reusing NonFiniteValue.
[[nodiscard]] inline bool isValidCameraBloom(const DecodedCameraBloom& bloom) {
  return std::isfinite(bloom.strength) && bloom.strength >= 0.0f && bloom.strength <= 1.0f &&
         std::isfinite(bloom.threshold) && bloom.threshold >= 0.0f;
}

[[nodiscard]] inline bool isValidCameraFog(const DecodedCameraFog& fog) {
  const auto colorOk = [](float c) { return std::isfinite(c) && c >= 0.0f && c <= kFogColorMax; };
  return colorOk(fog.colorR) && colorOk(fog.colorG) && colorOk(fog.colorB) && std::isfinite(fog.density) &&
         fog.density >= 0.0f && std::isfinite(fog.height) && std::isfinite(fog.heightFalloff) &&
         fog.heightFalloff >= 0.0f && std::isfinite(fog.maxOpacity) && fog.maxOpacity >= 0.0f &&
         fog.maxOpacity <= 1.0f;
}

// Plan 0040 (Q2 ruling): the scene grammar's own point-light capacity.
// Runtime's kMaxPointLights (scene_extraction.h) carries the same value;
// tests/runtime ties them by static_assert because ADR-0043 forbids this
// module from including a Runtime header. Deliberately not a Runtime
// constant: the grammar gate must work in cooker-side decode too.
inline constexpr std::uint32_t kMaxPointLightsPerScene = 64;
inline constexpr std::uint32_t kMaxAreaLightsPerScene = 16;
inline constexpr float kEmissiveOverrideColorMax = 65504.0f;

// Plan 0031 (Spec 0031 Requirement 6/7, ADR-0075 Decision 4): the
// fixed, finite authoring-domain policy for exposureCompensationEv --
// Atlantis::AssetSystem's own independent copy (Atlantis::Renderer
// carries the same values, separately, in src/renderer/src/exposure.h
// -- the two modules must not depend on each other).
inline constexpr float kExposureCompensationEvMin = -16.0f;
inline constexpr float kExposureCompensationEvMax = 16.0f;

// Plan 0018 Section P7 / ADR-0060 Decision item 1: materialAsset is an
// optional, second, independent reference -- std::nullopt means "no
// material scene binding for this node," Runtime's own existing
// fallback path (never this type's own concern, which stays a plain,
// Atlantis::AssetSystem-owned DTO naming no Renderer/RHI type).
struct DecodedRenderableEmissive {
  bool enabled = false;
  float colorR = 0.0f, colorG = 0.0f, colorB = 0.0f;

  [[nodiscard]] bool isDefault() const noexcept {
    return !enabled && std::bit_cast<std::uint32_t>(colorR) == 0 &&
           std::bit_cast<std::uint32_t>(colorG) == 0 && std::bit_cast<std::uint32_t>(colorB) == 0;
  }

  [[nodiscard]] bool isValid() const noexcept {
    const auto ok = [](float c) { return std::isfinite(c) && c >= 0.0f && c <= kEmissiveOverrideColorMax; };
    return ok(colorR) && ok(colorG) && ok(colorB);
  }
};

struct DecodedRenderable {
  atlantis::asset_system::AssetId meshAsset = 0;
  std::optional<atlantis::asset_system::AssetId> materialAsset;
  DecodedRenderableEmissive emissiveOverride;
};

enum class DecodedLightKind { Directional, Point, Area };
enum class DecodedAreaEmissionMode : std::uint32_t { DirectAndGi = 0, GiOnly = 1, DirectOnly = 2 };

inline constexpr float kLegacyMaxDirectionalShadowDepthOffset = 1.5f;
inline constexpr float kMaxDirectionalShadowDepthOffset = 8.0f;
inline constexpr float kDefaultDirectionalShadowWidth = 16.0f;
inline constexpr float kMaxDirectionalShadowWidth = 32.0f;
inline constexpr float kMaxDirectionalShadowCascadeDistance = 500.0f;

[[nodiscard]] constexpr bool isValidDirectionalShadowWidth(float width, bool directional) noexcept {
  return width >= kDefaultDirectionalShadowWidth && width <= kMaxDirectionalShadowWidth &&
         (directional || width == kDefaultDirectionalShadowWidth);
}

[[nodiscard]] constexpr bool isValidDirectionalShadowDepthOffset(float offset, bool directional) noexcept {
  return offset >= 0.0f && offset <= kMaxDirectionalShadowDepthOffset && (directional || offset == 0.0f);
}

[[nodiscard]] inline bool isValidDirectionalShadowCascadeDistance(float distance, bool directional) noexcept {
  return std::isfinite(distance) && distance >= 0.0f && distance <= kMaxDirectionalShadowCascadeDistance &&
         (directional || distance == 0.0f);
}

struct DecodedLight {
  DecodedLightKind kind = DecodedLightKind::Directional;
  float colorR = 1.0f, colorG = 1.0f, colorB = 1.0f;
  float intensity = 1.0f;
  float range = 0.0f;  // Point only; 0.0f for Directional
  bool castLocalShadow = false;
  float shadowDepthOffset = 0.0f;
  float shadowWidth = kDefaultDirectionalShadowWidth;
  bool shadowPcf = false;
  float shadowCascadeDistance = 0.0f;
  float areaWidth = 0.0f;
  float areaHeight = 0.0f;
  bool areaTwoSided = false;
  DecodedAreaEmissionMode areaMode = DecodedAreaEmissionMode::DirectAndGi;

  [[nodiscard]] constexpr bool needsShadowCoverageVersion() const noexcept {
    return shadowWidth != kDefaultDirectionalShadowWidth || shadowDepthOffset > kLegacyMaxDirectionalShadowDepthOffset;
  }

  [[nodiscard]] bool hasValidAreaFields() const noexcept {
    if (kind == DecodedLightKind::Area) {
      return std::isfinite(areaWidth) && areaWidth > 0.0f && std::isfinite(areaHeight) && areaHeight > 0.0f &&
             static_cast<std::uint32_t>(areaMode) <= static_cast<std::uint32_t>(DecodedAreaEmissionMode::DirectOnly);
    }
    return areaWidth == 0.0f && areaHeight == 0.0f && !areaTwoSided &&
           areaMode == DecodedAreaEmissionMode::DirectAndGi;
  }
};

}  // namespace atlantis::asset_system

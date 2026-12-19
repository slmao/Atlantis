#pragma once

#include <atlantis/asset_system/asset_id.h>
#include <atlantis/world/vec3.h>

namespace atlantis::world {

// Plan 0043 P3 (Spec 0043 R6-R7, ADR-0091 Decision 4): the camera's
// height-fog parameters, plain data like exposureCompensationEv. The
// defaults mean fog off (density 0); the value domain is the Asset
// System's cook/decode check, not World's.
struct CameraFog {
  Vec3 color{1.0f, 1.0f, 1.0f};  // linear HDR
  float density = 0.0f;           // per metre at `height`; 0 = off
  float height = 0.0f;            // reference height, metres
  float heightFalloff = 0.0f;     // per metre; 0 = homogeneous
  float maxOpacity = 1.0f;        // in [0, 1]
};

// Plan 0044 P3 (Spec 0044 R4, ADR-0092 Decision 4): the camera's bloom
// parameters, plain data like CameraFog. strength 0 means bloom off; the
// value domain is the Asset System's cook/decode check, not World's.
struct CameraBloom {
  float strength = 0.0f;   // in [0, 1]; 0 = off
  float threshold = 1.0f;  // scene-referred knee, >= 0
};

enum class ShadowGradeSwitch { Off, On };

struct CameraShadowGrade {
  ShadowGradeSwitch mode = ShadowGradeSwitch::Off;
  float strength = 0.0f;
  float lower = 0.030f;
  float upper = 0.110f;

  [[nodiscard]] bool active() const noexcept {
    return mode == ShadowGradeSwitch::On && strength > 0.0f && strength <= 1.0f &&
           lower >= 0.0f && lower < upper && upper <= 1.0f;
  }
};

enum class DepthOfFieldSwitch { Off, On };

struct CameraDepthOfField {
  DepthOfFieldSwitch mode = DepthOfFieldSwitch::Off;
  float focusDistance = 6.0f;
  float farTransition = 0.15f;
  float farBlurRadius = 1.32f;

  [[nodiscard]] bool active() const noexcept {
    return mode == DepthOfFieldSwitch::On && focusDistance >= 0.10f && focusDistance <= 1000.0f &&
           farTransition >= 0.001f && farTransition <= 2.0f && farBlurRadius > 0.0f && farBlurRadius <= 2.0f;
  }
};

enum class VignetteRoundedSwitch { Off, On };

struct CameraLens {
  float vignetteIntensity = 0.0f;
  float vignetteSmoothness = 0.2f;
  float vignetteRoundness = 1.0f;
  VignetteRoundedSwitch vignetteRounded = VignetteRoundedSwitch::Off;
  float chromaticAberrationIntensity = 0.0f;

  [[nodiscard]] bool vignetteActive() const noexcept {
    return vignetteIntensity > 0.0f && vignetteIntensity <= 1.0f &&
           vignetteSmoothness > 0.0f && vignetteSmoothness <= 1.0f &&
           vignetteRoundness >= 0.0f && vignetteRoundness <= 1.0f;
  }

  [[nodiscard]] bool chromaticAberrationActive() const noexcept {
    return chromaticAberrationIntensity > 0.0f && chromaticAberrationIntensity <= 1.0f;
  }

  [[nodiscard]] bool active() const noexcept {
    return vignetteActive() || chromaticAberrationActive();
  }
};

struct CameraAmbientOcclusion {
  float intensity = 1.0f;
  float radius = 2.5f;
  float maxRadiusPixels = 80.0f;
};

struct Camera {
  float fovYRadians = 0.0f;
  float nearZ = 0.0f;
  float farZ = 0.0f;
  float exposureCompensationEv = 0.0f;
  CameraFog fog;      // Plan 0043: trailing, so existing Camera{...} inits stay valid
  CameraBloom bloom;  // Plan 0044: trailing, likewise
  CameraShadowGrade shadowGrade;
  bool ambientOcclusion = false;
  bool temporalAntialiasing = false;
  bool screenSpaceDiffuseGi = false;
  asset_system::AssetId lookLutAsset{};
  float lookLutStrength = 0.0f;
  CameraDepthOfField depthOfField;
  CameraLens lens;
  CameraAmbientOcclusion ambientOcclusionParams;
};

}  // namespace atlantis::world

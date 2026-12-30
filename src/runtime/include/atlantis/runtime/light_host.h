#pragma once

#include <atlantis/runtime/scene_extraction.h>
#include <atlantis/renderer/volumetric_fog.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <span>
#include <vector>

namespace atlantis::runtime {

// Spec 0289 R2 / ADR 0326 D1-D2: immediate-mode runtime dynamic local light kind.
enum class DynamicLightKind : std::uint32_t {
  Point = 0,
  Spot = 1,
};

// Immediate-mode dynamic Point or Spot light submitted per frame (linear HDR RGB).
struct DynamicLightCommand {
  DynamicLightKind kind = DynamicLightKind::Point;
  std::array<float, 3> position{};
  float range = 10.0f;
  std::array<float, 3> color{1.0f, 1.0f, 1.0f};
  float intensity = 1.0f;
  std::array<float, 3> direction{0.0f, -1.0f, 0.0f};  // world dir from light toward scene (Spot only)
  float innerConeRadians = 0.4f;
  float outerConeRadians = 0.6f;
  std::int32_t priority = 0;
};

// Optional per-frame directional sun and height-fog override (Spec 0289 R2 / ADR 0326 D2).
struct AtmosphereOverrideCommand {
  bool overrideSunColorIntensity = false;
  std::array<float, 3> sunColor{1.0f, 1.0f, 1.0f};
  float sunIntensity = 1.0f;
  bool overrideSunDirection = false;
  std::array<float, 3> sunDirection{0.0f, -1.0f, 0.0f};
  bool overrideFog = false;
  std::array<float, 3> fogColor{0.6f, 0.7f, 0.8f};
  float fogDensity = 0.0f;
  float fogHeight = 0.0f;
  float fogHeightFalloff = 0.0f;
  float fogMaxOpacity = 1.0f;
};

// Spec 0315 / ADR 0349: opt-in DeferredResolve directional screen-space contact shadow controls.
struct ContactShadowSettings {
  float strength = 0.0f;
  float lengthMeters = 0.8f;
  float thicknessMeters = 0.25f;
  float distanceScale = 0.012f;
};

// Spec 0342 / ADR 0376 D2-D3: immediate-mode rectangular Area Lights & pure GI Emissive Cards.
inline constexpr std::uint32_t kAreaLightFlagTwoSided = 1u << 0;
inline constexpr std::uint32_t kAreaLightFlagAffectDirect = 1u << 1;
inline constexpr std::uint32_t kAreaLightFlagAffectGi = 1u << 2;
inline constexpr std::uint32_t kAreaLightValidFlagsMask =
    kAreaLightFlagTwoSided | kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi;

struct AreaLightCommand {
  std::array<float, 3> position{};
  float range = 10.0f;
  std::array<float, 3> right{1.0f, 0.0f, 0.0f};
  float halfWidth = 0.5f;
  std::array<float, 3> up{0.0f, 1.0f, 0.0f};
  float halfHeight = 0.5f;
  std::array<float, 3> color{1.0f, 1.0f, 1.0f};
  float intensity = 1.0f;
  std::uint32_t flags = kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi;
  std::int32_t priority = 0;
};

// Extracts active scene-authored Area lights with front normal cross(right, up) = normalize(-column2) (ADR 0380 D1).
[[nodiscard]] std::vector<AreaLightCommand> extractSceneAreaLights(std::span<const LightExtractionInput> lights);

// Spec 0343 / ADR 0377: opt-in filmic tone mapping, analytical color grading, and fog sun in-scattering.
enum class RuntimeToneMapOperator : std::uint32_t {
  Reinhard = 0,
  AcesFitted = 1,
  AgX = 2,
};

struct ColorGradingSettings {
  RuntimeToneMapOperator toneMapOperator = RuntimeToneMapOperator::Reinhard;
  float exposureBiasEv = 0.0f;
  float contrast = 1.0f;
  float saturation = 1.0f;
  float temperature = 0.0f;
  float tint = 0.0f;
  float agxPunchy = 0.0f;
  std::array<float, 3> liftRgb{0.0f, 0.0f, 0.0f};
  float fogSunInscatter = 0.0f;
  std::array<float, 3> gammaRgb{1.0f, 1.0f, 1.0f};
  std::array<float, 3> gainRgb{1.0f, 1.0f, 1.0f};

  [[nodiscard]] bool isDefault() const noexcept {
    return toneMapOperator == RuntimeToneMapOperator::Reinhard && exposureBiasEv == 0.0f && contrast == 1.0f &&
           saturation == 1.0f && temperature == 0.0f && tint == 0.0f && agxPunchy == 0.0f &&
           fogSunInscatter == 0.0f && liftRgb[0] == 0.0f && liftRgb[1] == 0.0f && liftRgb[2] == 0.0f &&
           gammaRgb[0] == 1.0f && gammaRgb[1] == 1.0f && gammaRgb[2] == 1.0f &&
           gainRgb[0] == 1.0f && gainRgb[1] == 1.0f && gainRgb[2] == 1.0f;
  }
};

// Spec 0349 / ADR 0383: Opt-in Froxel volumetric fog & volumetric light beam settings (0 B / 0 passes when off).
struct VolumetricFogSettings {
  bool enabled = false;
  float density = 0.0f;
  float anisotropy = 0.65f;
  std::array<float, 3> albedoRgb{0.90f, 0.92f, 0.96f};
  float extinctionScale = 1.0f;
  float heightBase = 0.0f;
  float heightFalloff = 0.15f;
  float maxDistance = 64.0f;
  float giContribution = 1.0f;
  float sunScatteringScale = 1.0f;
  float localLightScatteringScale = 1.0f;
  float temporalBlend = 0.85f;
  float affectSky = 1.0f;
  std::array<float, 3> ambientEmissionRgb{0.0f, 0.0f, 0.0f};

  [[nodiscard]] bool active() const noexcept { return enabled && density > 0.0f; }
};

[[nodiscard]] renderer::ViewVolumetricFogSettings toRendererVolumetricFog(
    const VolumetricFogSettings& settings) noexcept;

// Spec 0356 / ADR 0390: Analytical physical sky atmosphere & lockstep drifting cloud shadow controls.
struct SkyAtmosphereSettings {
  bool enabled = false;
  bool driveAmbientSh = false;
  float turbidity = 2.5f;
  float rayleighScale = 1.0f;
  float mieScale = 1.0f;
  float mieG = 0.76f;
  float sunDiskIntensity = 18.0f;
  float sunDiskAngularRadiusDeg = 0.65f;
  float exposure = 1.0f;
  std::array<float, 3> zenithTint{1.0f, 1.0f, 1.0f};
  std::array<float, 3> horizonTint{0.82f, 0.88f, 0.96f};
  std::array<float, 3> groundAlbedo{0.14f, 0.15f, 0.13f};
  float groundHorizonBlend = 0.18f;
  float cloudCoverage = 0.0f;
  float cloudShadowStrength = 0.0f;
  float cloudLayerOpacity = 0.0f;
  float cloudScaleMeters = 180.0f;
  float cloudSharpness = 2.0f;
  float cloudAltitudeMeters = 450.0f;
  float cloudSilverLining = 0.6f;
  std::array<float, 2> cloudWindOffsetXZ{0.0f, 0.0f};

  [[nodiscard]] bool active() const noexcept {
    return enabled || (cloudShadowStrength > 0.0f && cloudCoverage > 0.0f);
  }
};

[[nodiscard]] SkyAtmosphereData toGpuSkyAtmosphereData(const SkyAtmosphereSettings& settings) noexcept;

// Spec 0360 / ADR 0394: Opt-in zero-pass surface realism controls (PCSS, foliage SSS, water rain ripples).
struct SurfaceRealismSettings {
  float shadowSoftnessTan = 0.0f;
  float shadowMaxPenumbraTexels = 6.0f;
  float foliageTranslucency = 0.0f;
  float waterRainIntensity = 0.0f;

  [[nodiscard]] bool active() const noexcept {
    return shadowSoftnessTan > 0.0f || foliageTranslucency > 0.0f || waterRainIntensity > 0.0f;
  }
};

// Pure-CPU, zero-GPU-allocation Runtime host for dynamic Point/Spot/Area lights and live atmosphere overrides.
// Frame-thread-only; not thread-safe.
class DynamicLightHost {
 public:
  static constexpr std::uint32_t kMaxDynamicLights = kMaxPointLights;
  static constexpr std::uint32_t kMaxAreaLights = 16u;

  [[nodiscard]] static bool validateLight(const DynamicLightCommand& cmd) noexcept;
  [[nodiscard]] static bool validateAreaLight(const AreaLightCommand& cmd) noexcept;
  [[nodiscard]] static bool validateAtmosphereOverride(const AtmosphereOverrideCommand& cmd) noexcept;
  [[nodiscard]] static bool validateContactShadows(const ContactShadowSettings& settings) noexcept;
  [[nodiscard]] static bool validateColorGrading(const ColorGradingSettings& settings) noexcept;
  [[nodiscard]] static bool validateVolumetricFog(const VolumetricFogSettings& settings) noexcept;
  [[nodiscard]] static bool validateSkyAtmosphere(const SkyAtmosphereSettings& settings) noexcept;
  [[nodiscard]] static bool validateSurfaceRealism(const SurfaceRealismSettings& settings) noexcept;

  // Atomically validates and replaces active dynamic lights; leaves prior list untouched on failure.
  [[nodiscard]] bool setDynamicLights(std::span<const DynamicLightCommand> lights);
  void clearDynamicLights() noexcept;

  // Atomically validates, orthonormalizes, and replaces active rectangular Area Lights / Emissive Cards.
  [[nodiscard]] bool setAreaLights(std::span<const AreaLightCommand> lights);
  void clearAreaLights() noexcept;
  [[nodiscard]] bool hasAreaLights() const noexcept { return !areaLights_.empty(); }
  [[nodiscard]] std::size_t areaLightCount() const noexcept { return areaLights_.size(); }
  [[nodiscard]] std::span<const AreaLightCommand> areaLights() const noexcept { return areaLights_; }

  // Atomically validates and replaces atmosphere override; nullopt clears override.
  [[nodiscard]] bool setAtmosphereOverride(const std::optional<AtmosphereOverrideCommand>& overrideCmd) noexcept;
  void clearAtmosphereOverride() noexcept;

  // Atomically validates and updates contact shadow settings; clear resets to strength == 0.0 (Off).
  [[nodiscard]] bool setContactShadows(const ContactShadowSettings& settings) noexcept;
  void clearContactShadows() noexcept;
  [[nodiscard]] const ContactShadowSettings& contactShadows() const noexcept { return contactShadows_; }
  [[nodiscard]] bool hasContactShadows() const noexcept { return contactShadows_.strength > 0.0f; }

  // Atomically validates and updates filmic tone-mapping & color-grading controls; clear resets to Reinhard identity.
  [[nodiscard]] bool setColorGrading(const ColorGradingSettings& settings) noexcept;
  void clearColorGrading() noexcept;
  [[nodiscard]] const ColorGradingSettings& colorGrading() const noexcept { return colorGrading_; }
  [[nodiscard]] bool hasColorGrading() const noexcept { return !colorGrading_.isDefault(); }

  // Atomically validates and updates Froxel volumetric fog settings; clear disables with 0 GPU overhead.
  [[nodiscard]] bool setVolumetricFog(const VolumetricFogSettings& settings) noexcept;
  void clearVolumetricFog() noexcept;
  [[nodiscard]] const VolumetricFogSettings& volumetricFog() const noexcept { return volumetricFog_; }
  [[nodiscard]] bool hasVolumetricFog() const noexcept { return volumetricFog_.active(); }

  // Atomically validates and updates procedural physical sky & cloud shadow settings (Spec 0356 / ADR 0390).
  [[nodiscard]] bool setSkyAtmosphere(const SkyAtmosphereSettings& settings) noexcept;
  void clearSkyAtmosphere() noexcept;
  [[nodiscard]] const SkyAtmosphereSettings& skyAtmosphere() const noexcept { return skyAtmosphere_; }
  [[nodiscard]] bool hasSkyAtmosphere() const noexcept { return skyAtmosphere_.enabled; }
  [[nodiscard]] bool hasCloudShadows() const noexcept {
    return skyAtmosphere_.cloudShadowStrength > 0.0f && skyAtmosphere_.cloudCoverage > 0.0f;
  }
  // Returns cached L2 Sky SH for the active sky/sun; recomputes only when sky or sun changes (ignores wind drift).
  [[nodiscard]] const std::array<float, 36>& resolveProceduralSkyIrradianceSh(
      const FrameLightingData& lighting) const noexcept;

  // Atomically validates and updates zero-pass surface realism settings (Spec 0360 / ADR 0394).
  [[nodiscard]] bool setSurfaceRealism(const SurfaceRealismSettings& settings) noexcept;
  void clearSurfaceRealism() noexcept;
  [[nodiscard]] const SurfaceRealismSettings& surfaceRealism() const noexcept { return surfaceRealism_; }
  [[nodiscard]] bool hasSurfaceRealism() const noexcept { return surfaceRealism_.active(); }

  void clearAll() noexcept;

  [[nodiscard]] bool hasDynamicLights() const noexcept { return !lights_.empty(); }
  [[nodiscard]] std::size_t dynamicLightCount() const noexcept { return lights_.size(); }
  [[nodiscard]] bool hasAtmosphereOverride() const noexcept { return atmosphereOverride_.has_value(); }
  [[nodiscard]] const std::optional<AtmosphereOverrideCommand>& atmosphereOverride() const noexcept {
    return atmosphereOverride_;
  }

  // Merges dynamic lights after static scene lights in FrameLightingData (up to kMaxPointLights = 64)
  // and populates LocalLightSpotData. When static + dynamic > 64, sorts dynamic lights deterministically
  // by (priority desc, distanceSqToCamera asc, submissionIndex asc) with 0 heap allocations.
  void mergeIntoFrameLighting(FrameLightingData& lighting, LocalLightSpotData& spotData,
                              const std::array<float, 3>& cameraWorldPosition) const noexcept;

  // Merges runtime C ABI area lights ahead of scene-authored Area lights up to kMaxAreaLights (ADR 0380 D2).
  void mergeAreaLights(std::span<const LightExtractionInput> lightInputs, std::vector<AreaLightCommand>& out) const;

  // Applies active sun color/intensity/direction and height-fog overrides onto extracted frame state.
  void applyAtmosphereOverride(FrameLightingData& lighting, FogData& fog) const noexcept;

 private:
  std::vector<DynamicLightCommand> lights_;
  std::vector<AreaLightCommand> areaLights_;
  std::optional<AtmosphereOverrideCommand> atmosphereOverride_;
  ContactShadowSettings contactShadows_{};
  ColorGradingSettings colorGrading_{};
  VolumetricFogSettings volumetricFog_{};
  SkyAtmosphereSettings skyAtmosphere_{};
  SurfaceRealismSettings surfaceRealism_{};
  struct SkyShCacheKey {
    SkyAtmosphereData gpu{};
    bool hasSun = false;
    std::array<float, 3> sunDir{};
    std::array<float, 3> sunColor{};
    float sunIntensity = 0.0f;
  };
  mutable bool skyShCacheValid_ = false;
  mutable SkyShCacheKey skyShCacheKey_{};
  mutable std::array<float, 36> skyShCache_{};
};

}  // namespace atlantis::runtime

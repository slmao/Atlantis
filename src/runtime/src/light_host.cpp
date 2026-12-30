#include <atlantis/runtime/light_host.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstring>

namespace atlantis::runtime {
namespace {

constexpr float kHalfPi = 1.5707963267948966f;
constexpr float kDirLenSqEpsilon = 1e-8f;

[[nodiscard]] bool isFinite3(const std::array<float, 3>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

[[nodiscard]] bool isNonNegative3(const std::array<float, 3>& v) noexcept {
  return v[0] >= 0.0f && v[1] >= 0.0f && v[2] >= 0.0f;
}

[[nodiscard]] bool normalize3(const std::array<float, 3>& v, std::array<float, 3>& out) noexcept {
  if (!isFinite3(v)) return false;
  const float lenSq = v[0] * v[0] + v[1] * v[1] + v[2] * v[2];
  if (!std::isfinite(lenSq) || lenSq <= kDirLenSqEpsilon) return false;
  const float invLen = 1.0f / std::sqrt(lenSq);
  out = {v[0] * invLen, v[1] * invLen, v[2] * invLen};
  return true;
}

}  // namespace

bool DynamicLightHost::validateLight(const DynamicLightCommand& cmd) noexcept {
  if (cmd.kind != DynamicLightKind::Point && cmd.kind != DynamicLightKind::Spot) return false;
  if (!isFinite3(cmd.position)) return false;
  if (!std::isfinite(cmd.range) || cmd.range <= 0.0f) return false;
  if (!isFinite3(cmd.color) || !isNonNegative3(cmd.color)) return false;
  if (!std::isfinite(cmd.intensity) || cmd.intensity < 0.0f) return false;
  if (cmd.kind == DynamicLightKind::Spot) {
    std::array<float, 3> unitDir{};
    if (!normalize3(cmd.direction, unitDir)) return false;
    if (!std::isfinite(cmd.innerConeRadians) || !std::isfinite(cmd.outerConeRadians)) return false;
    if (cmd.innerConeRadians < 0.0f || cmd.outerConeRadians <= 0.0f) return false;
    if (cmd.innerConeRadians > cmd.outerConeRadians) return false;
    if (cmd.outerConeRadians > kHalfPi + 1e-5f) return false;
  }
  return true;
}

bool DynamicLightHost::validateAreaLight(const AreaLightCommand& cmd) noexcept {
  if ((cmd.flags & ~kAreaLightValidFlagsMask) != 0u) return false;
  if (!isFinite3(cmd.position) || !isFinite3(cmd.right) || !isFinite3(cmd.up)) return false;
  if (!std::isfinite(cmd.range) || cmd.range <= 0.0f) return false;
  if (!std::isfinite(cmd.halfWidth) || cmd.halfWidth <= 0.0f) return false;
  if (!std::isfinite(cmd.halfHeight) || cmd.halfHeight <= 0.0f) return false;
  if (!isFinite3(cmd.color) || !isNonNegative3(cmd.color)) return false;
  if (!std::isfinite(cmd.intensity) || cmd.intensity < 0.0f) return false;
  std::array<float, 3> r{};
  std::array<float, 3> u{};
  if (!normalize3(cmd.right, r) || !normalize3(cmd.up, u)) return false;
  // Reject collinear basis vectors (|cross(r, u)| <= 1e-4).
  const float cx = r[1] * u[2] - r[2] * u[1];
  const float cy = r[2] * u[0] - r[0] * u[2];
  const float cz = r[0] * u[1] - r[1] * u[0];
  const float crossLenSq = cx * cx + cy * cy + cz * cz;
  return std::isfinite(crossLenSq) && crossLenSq > 1e-8f;
}

bool DynamicLightHost::validateAtmosphereOverride(const AtmosphereOverrideCommand& cmd) noexcept {
  if (cmd.overrideSunColorIntensity) {
    if (!isFinite3(cmd.sunColor) || !isNonNegative3(cmd.sunColor)) return false;
    if (!std::isfinite(cmd.sunIntensity) || cmd.sunIntensity < 0.0f) return false;
  }
  if (cmd.overrideSunDirection) {
    std::array<float, 3> unitDir{};
    if (!normalize3(cmd.sunDirection, unitDir)) return false;
  }
  if (cmd.overrideFog) {
    if (!isFinite3(cmd.fogColor) || !isNonNegative3(cmd.fogColor)) return false;
    if (!std::isfinite(cmd.fogDensity) || cmd.fogDensity < 0.0f) return false;
    if (!std::isfinite(cmd.fogHeight)) return false;
    if (!std::isfinite(cmd.fogHeightFalloff) || cmd.fogHeightFalloff < 0.0f) return false;
    if (!std::isfinite(cmd.fogMaxOpacity) || cmd.fogMaxOpacity < 0.0f || cmd.fogMaxOpacity > 1.0f) return false;
  }
  return true;
}

bool DynamicLightHost::validateContactShadows(const ContactShadowSettings& settings) noexcept {
  if (!std::isfinite(settings.strength) || settings.strength < 0.0f || settings.strength > 1.0f) return false;
  if (!std::isfinite(settings.lengthMeters) || settings.lengthMeters < 0.05f || settings.lengthMeters > 8.0f) {
    return false;
  }
  if (!std::isfinite(settings.thicknessMeters) || settings.thicknessMeters < 0.01f ||
      settings.thicknessMeters > 4.0f) {
    return false;
  }
  if (!std::isfinite(settings.distanceScale) || settings.distanceScale < 0.0f || settings.distanceScale > 0.1f) {
    return false;
  }
  return true;
}

bool DynamicLightHost::validateColorGrading(const ColorGradingSettings& s) noexcept {
  const auto op = static_cast<std::uint32_t>(s.toneMapOperator);
  if (op > static_cast<std::uint32_t>(RuntimeToneMapOperator::AgX)) return false;
  if (!std::isfinite(s.exposureBiasEv) || s.exposureBiasEv < -8.0f || s.exposureBiasEv > 8.0f) return false;
  if (!std::isfinite(s.contrast) || s.contrast < 0.25f || s.contrast > 2.5f) return false;
  if (!std::isfinite(s.saturation) || s.saturation < 0.0f || s.saturation > 2.0f) return false;
  if (!std::isfinite(s.temperature) || s.temperature < -1.0f || s.temperature > 1.0f) return false;
  if (!std::isfinite(s.tint) || s.tint < -1.0f || s.tint > 1.0f) return false;
  if (!std::isfinite(s.agxPunchy) || s.agxPunchy < 0.0f || s.agxPunchy > 1.0f) return false;
  if (!std::isfinite(s.fogSunInscatter) || s.fogSunInscatter < 0.0f || s.fogSunInscatter > 4.0f) return false;
  for (int i = 0; i < 3; ++i) {
    if (!std::isfinite(s.liftRgb[i]) || s.liftRgb[i] < -0.5f || s.liftRgb[i] > 0.5f) return false;
    if (!std::isfinite(s.gammaRgb[i]) || s.gammaRgb[i] < 0.25f || s.gammaRgb[i] > 4.0f) return false;
    if (!std::isfinite(s.gainRgb[i]) || s.gainRgb[i] < 0.0f || s.gainRgb[i] > 4.0f) return false;
  }
  return true;
}

bool DynamicLightHost::validateVolumetricFog(const VolumetricFogSettings& s) noexcept {
  if (!std::isfinite(s.density) || s.density < 0.0f || s.density > 2.0f) return false;
  if (!std::isfinite(s.anisotropy) || s.anisotropy < -0.9f || s.anisotropy > 0.9f) return false;
  if (!std::isfinite(s.extinctionScale) || s.extinctionScale < 0.1f || s.extinctionScale > 4.0f) return false;
  if (!std::isfinite(s.heightBase)) return false;
  if (!std::isfinite(s.heightFalloff) || s.heightFalloff < 0.0f || s.heightFalloff > 4.0f) return false;
  if (!std::isfinite(s.maxDistance) || s.maxDistance < 8.0f || s.maxDistance > 256.0f) return false;
  if (!std::isfinite(s.giContribution) || s.giContribution < 0.0f || s.giContribution > 4.0f) return false;
  if (!std::isfinite(s.sunScatteringScale) || s.sunScatteringScale < 0.0f || s.sunScatteringScale > 8.0f) return false;
  if (!std::isfinite(s.localLightScatteringScale) || s.localLightScatteringScale < 0.0f ||
      s.localLightScatteringScale > 8.0f) {
    return false;
  }
  if (!std::isfinite(s.temporalBlend) || s.temporalBlend < 0.0f || s.temporalBlend > 0.95f) return false;
  if (!std::isfinite(s.affectSky) || s.affectSky < 0.0f || s.affectSky > 1.0f) return false;
  for (int i = 0; i < 3; ++i) {
    if (!std::isfinite(s.albedoRgb[i]) || s.albedoRgb[i] < 0.0f || s.albedoRgb[i] > 1.0f) return false;
    if (!std::isfinite(s.ambientEmissionRgb[i]) || s.ambientEmissionRgb[i] < 0.0f ||
        s.ambientEmissionRgb[i] > 10.0f) {
      return false;
    }
  }
  return true;
}

renderer::ViewVolumetricFogSettings toRendererVolumetricFog(const VolumetricFogSettings& s) noexcept {
  return renderer::ViewVolumetricFogSettings{
      .enabled = s.enabled,
      .density = s.density,
      .anisotropy = s.anisotropy,
      .albedoRgb = s.albedoRgb,
      .extinctionScale = s.extinctionScale,
      .heightBase = s.heightBase,
      .heightFalloff = s.heightFalloff,
      .maxDistance = s.maxDistance,
      .giContribution = s.giContribution,
      .sunScatteringScale = s.sunScatteringScale,
      .localLightScatteringScale = s.localLightScatteringScale,
      .temporalBlend = s.temporalBlend,
      .affectSky = s.affectSky,
      .ambientEmissionRgb = s.ambientEmissionRgb,
  };
}

bool DynamicLightHost::validateSkyAtmosphere(const SkyAtmosphereSettings& s) noexcept {
  return std::isfinite(s.turbidity) && s.turbidity >= 1.0f && s.turbidity <= 10.0f &&
         std::isfinite(s.rayleighScale) && s.rayleighScale >= 0.0f && s.rayleighScale <= 4.0f &&
         std::isfinite(s.mieScale) && s.mieScale >= 0.0f && s.mieScale <= 4.0f &&
         std::isfinite(s.mieG) && s.mieG >= 0.0f && s.mieG <= 0.95f &&
         std::isfinite(s.sunDiskIntensity) && s.sunDiskIntensity >= 0.0f && s.sunDiskIntensity <= 100.0f &&
         std::isfinite(s.sunDiskAngularRadiusDeg) && s.sunDiskAngularRadiusDeg >= 0.1f &&
         s.sunDiskAngularRadiusDeg <= 10.0f &&
         std::isfinite(s.exposure) && s.exposure >= 0.05f && s.exposure <= 8.0f &&
         isFinite3(s.zenithTint) && s.zenithTint[0] >= 0.0f && s.zenithTint[1] >= 0.0f && s.zenithTint[2] >= 0.0f &&
         isFinite3(s.horizonTint) && s.horizonTint[0] >= 0.0f && s.horizonTint[1] >= 0.0f &&
         s.horizonTint[2] >= 0.0f &&
         isFinite3(s.groundAlbedo) && s.groundAlbedo[0] >= 0.0f && s.groundAlbedo[1] >= 0.0f &&
         s.groundAlbedo[2] >= 0.0f &&
         std::isfinite(s.groundHorizonBlend) && s.groundHorizonBlend >= 0.0f && s.groundHorizonBlend <= 1.0f &&
         std::isfinite(s.cloudCoverage) && s.cloudCoverage >= 0.0f && s.cloudCoverage <= 1.0f &&
         std::isfinite(s.cloudShadowStrength) && s.cloudShadowStrength >= 0.0f && s.cloudShadowStrength <= 1.0f &&
         std::isfinite(s.cloudLayerOpacity) && s.cloudLayerOpacity >= 0.0f && s.cloudLayerOpacity <= 1.0f &&
         std::isfinite(s.cloudScaleMeters) && s.cloudScaleMeters >= 1.0f &&
         std::isfinite(s.cloudSharpness) && s.cloudSharpness >= 0.5f && s.cloudSharpness <= 8.0f &&
         std::isfinite(s.cloudAltitudeMeters) && s.cloudAltitudeMeters >= 10.0f &&
         std::isfinite(s.cloudSilverLining) && s.cloudSilverLining >= 0.0f && s.cloudSilverLining <= 4.0f &&
         std::isfinite(s.cloudWindOffsetXZ[0]) && std::isfinite(s.cloudWindOffsetXZ[1]);
}

bool DynamicLightHost::validateSurfaceRealism(const SurfaceRealismSettings& s) noexcept {
  return std::isfinite(s.shadowSoftnessTan) && s.shadowSoftnessTan >= 0.0f && s.shadowSoftnessTan <= 0.15f &&
         std::isfinite(s.shadowMaxPenumbraTexels) && s.shadowMaxPenumbraTexels >= 1.0f &&
         s.shadowMaxPenumbraTexels <= 12.0f &&
         std::isfinite(s.foliageTranslucency) && s.foliageTranslucency >= 0.0f && s.foliageTranslucency <= 2.0f &&
         std::isfinite(s.waterRainIntensity) && s.waterRainIntensity >= 0.0f && s.waterRainIntensity <= 2.0f;
}

SkyAtmosphereData toGpuSkyAtmosphereData(const SkyAtmosphereSettings& s) noexcept {
  if (!s.active()) return SkyAtmosphereData{};
  SkyAtmosphereData out{};
  const float cosDisk = std::cos(s.sunDiskAngularRadiusDeg * (kPi / 180.0f));
  out.skyParams0[0] = s.enabled ? 1.0f : 0.0f;
  out.skyParams0[1] = s.turbidity;
  out.skyParams0[2] = s.rayleighScale;
  out.skyParams0[3] = s.mieScale;
  out.skyParams1[0] = s.mieG;
  out.skyParams1[1] = s.sunDiskIntensity;
  out.skyParams1[2] = cosDisk;
  out.skyParams1[3] = s.exposure;
  out.skyParams2[0] = s.zenithTint[0];
  out.skyParams2[1] = s.zenithTint[1];
  out.skyParams2[2] = s.zenithTint[2];
  out.skyParams2[3] = s.groundHorizonBlend;
  out.skyParams3[0] = s.horizonTint[0];
  out.skyParams3[1] = s.horizonTint[1];
  out.skyParams3[2] = s.horizonTint[2];
  out.skyParams3[3] = s.cloudLayerOpacity;
  out.skyParams4[0] = s.groundAlbedo[0];
  out.skyParams4[1] = s.groundAlbedo[1];
  out.skyParams4[2] = s.groundAlbedo[2];
  out.skyParams4[3] = s.cloudSilverLining;
  out.cloudParams0[0] = s.cloudCoverage;
  out.cloudParams0[1] = s.cloudShadowStrength;
  out.cloudParams0[2] = s.cloudScaleMeters;
  out.cloudParams0[3] = s.cloudSharpness;
  out.cloudParams1[0] = s.cloudWindOffsetXZ[0];
  out.cloudParams1[1] = s.cloudWindOffsetXZ[1];
  out.cloudParams1[2] = s.cloudAltitudeMeters;
  out.cloudParams1[3] = 0.0f;
  return out;
}

bool DynamicLightHost::setDynamicLights(std::span<const DynamicLightCommand> lights) {
  if (lights.size() > kMaxDynamicLights) return false;
  for (const auto& cmd : lights) {
    if (!validateLight(cmd)) return false;
  }
  lights_.clear();
  lights_.reserve(lights.size());
  for (DynamicLightCommand cmd : lights) {
    if (cmd.kind == DynamicLightKind::Spot) {
      std::array<float, 3> unitDir{};
      (void)normalize3(cmd.direction, unitDir);
      cmd.direction = unitDir;
      cmd.outerConeRadians = std::min(cmd.outerConeRadians, kHalfPi);
      cmd.innerConeRadians = std::min(cmd.innerConeRadians, cmd.outerConeRadians);
    }
    lights_.push_back(cmd);
  }
  return true;
}

void DynamicLightHost::clearDynamicLights() noexcept { lights_.clear(); }

bool DynamicLightHost::setAreaLights(std::span<const AreaLightCommand> lights) {
  if (lights.size() > kMaxAreaLights) return false;
  for (const auto& cmd : lights) {
    if (!validateAreaLight(cmd)) return false;
  }
  areaLights_.clear();
  areaLights_.reserve(lights.size());
  for (AreaLightCommand cmd : lights) {
    std::array<float, 3> r{};
    (void)normalize3(cmd.right, r);
    const float proj = cmd.up[0] * r[0] + cmd.up[1] * r[1] + cmd.up[2] * r[2];
    const std::array<float, 3> orthoUp{cmd.up[0] - r[0] * proj, cmd.up[1] - r[1] * proj, cmd.up[2] - r[2] * proj};
    std::array<float, 3> u{};
    (void)normalize3(orthoUp, u);
    cmd.right = r;
    cmd.up = u;
    areaLights_.push_back(cmd);
  }
  // Stable deterministic ordering: priority desc, submission index asc.
  std::stable_sort(areaLights_.begin(), areaLights_.end(),
                   [](const AreaLightCommand& a, const AreaLightCommand& b) { return a.priority > b.priority; });
  return true;
}

void DynamicLightHost::clearAreaLights() noexcept { areaLights_.clear(); }

namespace {
bool tryBuildSceneAreaLight(const LightExtractionInput& input, AreaLightCommand& cmd) noexcept {
  if (input.light.kind != atlantis::world::LightKind::Area) return false;
  const Mat4& m = input.worldMatrix;
  std::array<float, 3> right{};
  if (!normalize3({-m[0], -m[1], -m[2]}, right)) return false;
  const std::array<float, 3> col1{m[4], m[5], m[6]};
  if (!isFinite3(col1)) return false;
  const float proj = col1[0] * right[0] + col1[1] * right[1] + col1[2] * right[2];
  std::array<float, 3> up{};
  if (!normalize3({col1[0] - right[0] * proj, col1[1] - right[1] * proj, col1[2] - right[2] * proj}, up)) {
    return false;
  }

  std::uint32_t flags = input.light.areaTwoSided ? kAreaLightFlagTwoSided : 0u;
  switch (input.light.areaMode) {
    case atlantis::world::AreaEmissionMode::DirectAndGi:
      flags |= kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi;
      break;
    case atlantis::world::AreaEmissionMode::GiOnly:
      flags |= kAreaLightFlagAffectGi;
      break;
    case atlantis::world::AreaEmissionMode::DirectOnly:
      flags |= kAreaLightFlagAffectDirect;
      break;
  }

  cmd = AreaLightCommand{};
  cmd.position = {m[12], m[13], m[14]};
  cmd.range = input.light.range;
  cmd.right = right;
  cmd.halfWidth = input.light.areaWidth * 0.5f;
  cmd.up = up;
  cmd.halfHeight = input.light.areaHeight * 0.5f;
  cmd.color = {input.light.color.x, input.light.color.y, input.light.color.z};
  cmd.intensity = input.light.intensity;
  cmd.flags = flags;
  return DynamicLightHost::validateAreaLight(cmd);
}
}  // namespace

std::vector<AreaLightCommand> extractSceneAreaLights(std::span<const LightExtractionInput> lights) {
  std::vector<AreaLightCommand> out;
  for (const LightExtractionInput& input : lights) {
    if (out.size() >= DynamicLightHost::kMaxAreaLights) break;
    AreaLightCommand cmd{};
    if (tryBuildSceneAreaLight(input, cmd)) out.push_back(cmd);
  }
  return out;
}

void DynamicLightHost::mergeAreaLights(std::span<const LightExtractionInput> lightInputs,
                                       std::vector<AreaLightCommand>& out) const {
  out.clear();
  for (const auto& al : areaLights_) {
    if (out.size() >= kMaxAreaLights) return;
    out.push_back(al);
  }
  for (const LightExtractionInput& input : lightInputs) {
    if (out.size() >= kMaxAreaLights) break;
    AreaLightCommand cmd{};
    if (tryBuildSceneAreaLight(input, cmd)) out.push_back(cmd);
  }
}

bool DynamicLightHost::setAtmosphereOverride(const std::optional<AtmosphereOverrideCommand>& overrideCmd) noexcept {
  if (!overrideCmd.has_value()) {
    atmosphereOverride_.reset();
    return true;
  }
  if (!validateAtmosphereOverride(*overrideCmd)) return false;
  AtmosphereOverrideCommand normalized = *overrideCmd;
  if (normalized.overrideSunDirection) {
    std::array<float, 3> unitDir{};
    (void)normalize3(normalized.sunDirection, unitDir);
    normalized.sunDirection = unitDir;
  }
  atmosphereOverride_ = normalized;
  return true;
}

void DynamicLightHost::clearAtmosphereOverride() noexcept { atmosphereOverride_.reset(); }

bool DynamicLightHost::setContactShadows(const ContactShadowSettings& settings) noexcept {
  if (!validateContactShadows(settings)) return false;
  contactShadows_ = settings;
  return true;
}

void DynamicLightHost::clearContactShadows() noexcept { contactShadows_ = ContactShadowSettings{}; }

bool DynamicLightHost::setColorGrading(const ColorGradingSettings& settings) noexcept {
  if (!validateColorGrading(settings)) return false;
  colorGrading_ = settings;
  return true;
}

void DynamicLightHost::clearColorGrading() noexcept { colorGrading_ = ColorGradingSettings{}; }

bool DynamicLightHost::setVolumetricFog(const VolumetricFogSettings& settings) noexcept {
  if (!validateVolumetricFog(settings)) return false;
  volumetricFog_ = settings;
  return true;
}

void DynamicLightHost::clearVolumetricFog() noexcept { volumetricFog_ = VolumetricFogSettings{}; }

bool DynamicLightHost::setSkyAtmosphere(const SkyAtmosphereSettings& settings) noexcept {
  if (!validateSkyAtmosphere(settings)) return false;
  skyAtmosphere_ = settings;
  return true;
}

void DynamicLightHost::clearSkyAtmosphere() noexcept {
  skyAtmosphere_ = SkyAtmosphereSettings{};
  skyShCacheValid_ = false;
}

bool DynamicLightHost::setSurfaceRealism(const SurfaceRealismSettings& settings) noexcept {
  if (!validateSurfaceRealism(settings)) return false;
  surfaceRealism_ = settings;
  return true;
}

void DynamicLightHost::clearSurfaceRealism() noexcept { surfaceRealism_ = SurfaceRealismSettings{}; }

const std::array<float, 36>& DynamicLightHost::resolveProceduralSkyIrradianceSh(
    const FrameLightingData& lighting) const noexcept {
  SkyShCacheKey key{};
  key.gpu = toGpuSkyAtmosphereData(skyAtmosphere_);
  // Exclude wind drift offset so animated cloud motion never forces SH recomputation.
  key.gpu.cloudParams1[0] = 0.0f;
  key.gpu.cloudParams1[1] = 0.0f;
  key.hasSun = lighting.directionalLightCount > 0u;
  if (key.hasSun) {
    const auto& d = lighting.directionalLights[0];
    key.sunDir = {-d.direction[0], -d.direction[1], -d.direction[2]};
    key.sunColor = {d.color[0], d.color[1], d.color[2]};
    key.sunIntensity = d.intensity;
  }
  const bool cacheHit =
      skyShCacheValid_ && std::memcmp(&key.gpu, &skyShCacheKey_.gpu, sizeof(SkyAtmosphereData)) == 0 &&
      key.hasSun == skyShCacheKey_.hasSun && key.sunDir == skyShCacheKey_.sunDir &&
      key.sunColor == skyShCacheKey_.sunColor && key.sunIntensity == skyShCacheKey_.sunIntensity;
  if (!cacheHit) {
    skyShCache_ = computeProceduralSkyIrradianceSh(
        key.gpu, Vec3{key.sunDir[0], key.sunDir[1], key.sunDir[2]}, key.sunColor, key.sunIntensity, key.hasSun);
    skyShCacheKey_ = key;
    skyShCacheValid_ = true;
  }
  return skyShCache_;
}

void DynamicLightHost::clearAll() noexcept {
  lights_.clear();
  areaLights_.clear();
  atmosphereOverride_.reset();
  contactShadows_ = ContactShadowSettings{};
  colorGrading_ = ColorGradingSettings{};
  volumetricFog_ = VolumetricFogSettings{};
  skyAtmosphere_ = SkyAtmosphereSettings{};
  surfaceRealism_ = SurfaceRealismSettings{};
  skyShCacheValid_ = false;
}

void DynamicLightHost::mergeIntoFrameLighting(FrameLightingData& lighting, LocalLightSpotData& spotData,
                                              const std::array<float, 3>& cameraWorldPosition) const noexcept {
  spotData = LocalLightSpotData{};
  const std::uint32_t staticCount = std::min(lighting.pointLightCount, kMaxPointLights);
  lighting.pointLightCount = staticCount;
  if (lights_.empty() || staticCount >= kMaxPointLights) return;

  const std::uint32_t remaining = kMaxPointLights - staticCount;
  const std::uint32_t dynamicCount = static_cast<std::uint32_t>(std::min<std::size_t>(lights_.size(), kMaxDynamicLights));

  std::array<std::uint32_t, kMaxDynamicLights> order{};
  for (std::uint32_t i = 0; i < dynamicCount; ++i) order[i] = i;

  if (dynamicCount > remaining) {
    std::array<float, kMaxDynamicLights> distSq{};
    for (std::uint32_t i = 0; i < dynamicCount; ++i) {
      const float dx = lights_[i].position[0] - cameraWorldPosition[0];
      const float dy = lights_[i].position[1] - cameraWorldPosition[1];
      const float dz = lights_[i].position[2] - cameraWorldPosition[2];
      distSq[i] = dx * dx + dy * dy + dz * dz;
    }
    std::sort(order.begin(), order.begin() + dynamicCount, [&](std::uint32_t a, std::uint32_t b) {
      if (lights_[a].priority != lights_[b].priority) {
        return lights_[a].priority > lights_[b].priority;
      }
      if (distSq[a] != distSq[b]) {
        return distSq[a] < distSq[b];
      }
      return a < b;
    });
  }

  const std::uint32_t take = std::min(dynamicCount, remaining);
  for (std::uint32_t k = 0; k < take; ++k) {
    const DynamicLightCommand& src = lights_[order[k]];
    const std::uint32_t dstSlot = staticCount + k;
    auto& dstLight = lighting.pointLights[dstSlot];
    dstLight.position[0] = src.position[0];
    dstLight.position[1] = src.position[1];
    dstLight.position[2] = src.position[2];
    dstLight.range = src.range;
    dstLight.color[0] = src.color[0];
    dstLight.color[1] = src.color[1];
    dstLight.color[2] = src.color[2];
    dstLight.intensity = src.intensity;

    if (src.kind == DynamicLightKind::Spot) {
      auto& dstSpot = spotData.spotCones[dstSlot];
      dstSpot.direction[0] = src.direction[0];
      dstSpot.direction[1] = src.direction[1];
      dstSpot.direction[2] = src.direction[2];
      dstSpot.packedCones = packSpotConeHalf2(src.innerConeRadians, src.outerConeRadians);
    }
  }
  lighting.pointLightCount = staticCount + take;
}

void DynamicLightHost::applyAtmosphereOverride(FrameLightingData& lighting, FogData& fog) const noexcept {
  if (colorGrading_.fogSunInscatter > 0.0f) {
    fog.sunInscatter = colorGrading_.fogSunInscatter;
  }
  if (!atmosphereOverride_.has_value()) return;
  const AtmosphereOverrideCommand& ov = *atmosphereOverride_;

  if (ov.overrideSunDirection) {
    if (lighting.directionalLightCount == 0u) {
      lighting.directionalLightCount = 1u;
      lighting.directionalLights[0].shadowPcf = 1.0f;
      lighting.directionalLights[0].color[0] = ov.overrideSunColorIntensity ? ov.sunColor[0] : 1.0f;
      lighting.directionalLights[0].color[1] = ov.overrideSunColorIntensity ? ov.sunColor[1] : 1.0f;
      lighting.directionalLights[0].color[2] = ov.overrideSunColorIntensity ? ov.sunColor[2] : 1.0f;
      lighting.directionalLights[0].intensity = ov.overrideSunColorIntensity ? ov.sunIntensity : 1.0f;
    }
    lighting.directionalLights[0].direction[0] = ov.sunDirection[0];
    lighting.directionalLights[0].direction[1] = ov.sunDirection[1];
    lighting.directionalLights[0].direction[2] = ov.sunDirection[2];
  }
  if (ov.overrideSunColorIntensity && lighting.directionalLightCount > 0u) {
    lighting.directionalLights[0].color[0] = ov.sunColor[0];
    lighting.directionalLights[0].color[1] = ov.sunColor[1];
    lighting.directionalLights[0].color[2] = ov.sunColor[2];
    lighting.directionalLights[0].intensity = ov.sunIntensity;
  }
  if (ov.overrideFog) {
    fog.color[0] = ov.fogColor[0];
    fog.color[1] = ov.fogColor[1];
    fog.color[2] = ov.fogColor[2];
    fog.density = ov.fogDensity;
    fog.height = ov.fogHeight;
    fog.heightFalloff = ov.fogHeightFalloff;
    fog.maxOpacity = ov.fogMaxOpacity;
  }
}

}  // namespace atlantis::runtime

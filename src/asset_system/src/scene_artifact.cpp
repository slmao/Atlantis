#include <atlantis/asset_system/scene_artifact.h>
#include <atlantis/asset_system/scene_source.h>

#include <algorithm>
#include <array>
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdint>

namespace atlantis::asset_system {

namespace {

constexpr std::array<char, 4> kMagic = {'A', 'S', 'C', 'N'};

// Duplicated from mesh_artifact.cpp's own identical helpers rather
// than shared, matching that file's own file-local, not-exported
// precedent.
void appendU32LE(std::vector<std::byte>& out, std::uint32_t value) {
  for (std::size_t i = 0; i < 4; ++i) out.push_back(static_cast<std::byte>((value >> (8 * i)) & 0xFFU));
}

void appendU64LE(std::vector<std::byte>& out, std::uint64_t value) {
  for (std::size_t i = 0; i < 8; ++i) out.push_back(static_cast<std::byte>((value >> (8 * i)) & 0xFFU));
}

void appendFloatLE(std::vector<std::byte>& out, float value) { appendU32LE(out, std::bit_cast<std::uint32_t>(value)); }

[[nodiscard]] std::uint32_t readU32LE(const std::byte* bytes) {
  std::uint32_t value = 0;
  for (std::size_t i = 0; i < 4; ++i) value |= static_cast<std::uint32_t>(bytes[i]) << (8 * i);
  return value;
}

[[nodiscard]] std::uint64_t readU64LE(const std::byte* bytes) {
  std::uint64_t value = 0;
  for (std::size_t i = 0; i < 8; ++i) value |= static_cast<std::uint64_t>(bytes[i]) << (8 * i);
  return value;
}

[[nodiscard]] float readFloatLE(const std::byte* bytes) { return std::bit_cast<float>(readU32LE(bytes)); }

// Array-index-based ancestor walk -- a second, independent instance of
// the same cycle-detection algorithm cookScene()'s own node_id-keyed
// walk uses (Plan 0015 Section D4 step 5 / D6 step 6), applied here to
// already-range-checked array indices. Only safe to call after every
// parent index has already been confirmed < parents.size().
//
// Three-state (Unvisited/Visiting/Done) iterative marking, not a naive
// per-node ancestor walk: a naive walk starting fresh from every node
// is worst-case O(n^2) (e.g. a long acyclic chain with no shared
// suffix caching) -- for a decode path that must never trust a
// declared node_count up to kMaxSceneArtifactNodeCount, that is a real
// hardening gap against a maliciously crafted artifact, not merely a
// style preference. Marking every node Done exactly once means the
// total work across all starting points is O(n): a node already Done
// short-circuits immediately, and re-encountering a node already
// Visiting in the CURRENT walk is exactly a cycle.
[[nodiscard]] bool hasCycleByIndex(const std::vector<std::optional<std::size_t>>& parents) {
  enum class State : std::uint8_t { Unvisited, Visiting, Done };
  const std::size_t n = parents.size();
  std::vector<State> state(n, State::Unvisited);
  std::vector<std::size_t> path;

  for (std::size_t start = 0; start < n; ++start) {
    if (state[start] != State::Unvisited) continue;

    path.clear();
    std::size_t current = start;
    while (true) {
      if (state[current] == State::Visiting) return true;
      if (state[current] == State::Done) break;
      state[current] = State::Visiting;
      path.push_back(current);
      if (!parents[current].has_value()) break;
      current = *parents[current];
    }
    for (std::size_t node : path) state[node] = State::Done;
  }
  return false;
}

}  // namespace

std::vector<std::byte> encodeSceneArtifact(const std::vector<ValidatedSceneNode>& nodes,
                                            const std::vector<std::optional<std::size_t>>& parents,
                                            std::optional<std::size_t> activeCameraIndex,
                                            const std::vector<EntityGuid>& entityGuids,
                                            std::optional<AssetGuid> environment, bool blackSkyBackground) {
  std::vector<std::byte> out;
  const auto selected = std::find_if(nodes.begin(), nodes.end(), [](const auto& node) {
    return node.light && node.light->castLocalShadow;
  });
  const bool hasLocalShadow = selected != nodes.end();
  const auto receiver = std::ranges::find_if(nodes, [](const auto& node) { return node.planarReflection; });
  const bool hasPlanarReflection = receiver != nodes.end();
  const bool hasShadowGrade = std::ranges::any_of(nodes, [](const auto& node) {
    return node.camera && !node.camera->shadowGrade.isDefault();
  });
  const bool hasAmbientOcclusion = std::ranges::any_of(nodes, [](const auto& node) {
    return node.camera && node.camera->ambientOcclusion;
  });
  const bool hasTemporalAntialiasing = std::ranges::any_of(nodes, [](const auto& node) {
    return node.camera && node.camera->temporalAntialiasing;
  });
  const bool hasScreenSpaceDiffuseGi = std::ranges::any_of(nodes, [](const auto& node) {
    return node.camera && node.camera->screenSpaceDiffuseGi;
  });
  const bool hasDepthOfField = std::ranges::any_of(nodes, [](const auto& node) {
    return node.camera && !node.camera->depthOfField.isDefault();
  });
  const bool hasVignette = std::ranges::any_of(nodes, [](const auto& node) {
    return node.camera && !node.camera->lens.isVignetteDefault();
  });
  const bool hasChromaticAberration = std::ranges::any_of(nodes, [](const auto& node) {
    return node.camera && !node.camera->lens.isChromaticAberrationDefault();
  });
  const bool hasLens = hasVignette || hasChromaticAberration;
  const bool hasAmbientOcclusionParams = std::ranges::any_of(nodes, [](const auto& node) {
    return node.camera && !node.camera->ambientOcclusionParams.isDefault();
  });
  const bool hasLookLut = std::ranges::any_of(nodes, [](const auto& node) {
    return node.camera && node.camera->hasLookLutSettings();
  });
  const bool hasShadowPcf = std::ranges::any_of(nodes, [](const auto& node) {
    return node.light && node.light->shadowPcf;
  });
  const bool hasShadowCascades = std::ranges::any_of(nodes, [](const auto& node) {
    return node.light && node.light->shadowCascadeDistance != 0.0f;
  });
  const bool hasShadowCoverage = std::ranges::any_of(nodes, [](const auto& node) {
    return node.light && node.light->needsShadowCoverageVersion();
  });
  const bool hasShadowDepthOffset = std::ranges::any_of(nodes, [](const auto& node) {
    return node.light && node.light->shadowDepthOffset != 0.0f;
  });
  const bool hasAreaLights = std::ranges::any_of(nodes, [](const auto& node) {
    return node.light && node.light->kind == DecodedLightKind::Area;
  });
  const bool hasEmissiveOverride = std::ranges::any_of(nodes, [](const auto& node) {
    return node.renderable && !node.renderable->emissiveOverride.isDefault();
  });
  const bool hasAreaLightsOrEmissive = hasAreaLights || hasEmissiveOverride;
  const auto recordSize = kSceneArtifactNodeRecordSizeBytes + (hasShadowGrade ? 16 : 0) +
      (hasShadowDepthOffset ? 4 : 0) + (hasAmbientOcclusion ? 4 : 0) + (hasTemporalAntialiasing ? 4 : 0) + (hasScreenSpaceDiffuseGi ? 4 : 0);
  const auto lookLutBytes = hasLookLut ? 20U : 0U;
  const auto dofBytes = hasDepthOfField ? 13U : 0U;
  const auto pcfBytes = hasShadowPcf ? 4U : 0U;
  const auto vignetteBytes = hasVignette ? 13U : 0U;
  const auto caBytes = hasChromaticAberration ? 4U : 0U;
  const auto aoParamsBytes = hasAmbientOcclusionParams ? 12U : 0U;
  const auto cascadesBytes = hasShadowCascades ? 4U : 0U;
  const auto areaBytes = hasAreaLights ? 16U : 0U;
  const auto emissiveBytes = hasEmissiveOverride ? 16U : 0U;
  const auto stride = recordSize + lookLutBytes + dofBytes + (hasShadowCoverage ? 4U : 0U) + pcfBytes + vignetteBytes +
                      caBytes + aoParamsBytes + cascadesBytes + areaBytes + emissiveBytes;
  const auto extensionSize = (environment ? environment->bytes.size() : 0) +
      (hasLocalShadow ? 4 : 0) + (hasPlanarReflection ? 4 : 0);
  out.reserve(kSceneArtifactHeaderSizeBytes + extensionSize + nodes.size() * stride);

  for (char c : kMagic) out.push_back(static_cast<std::byte>(c));
  const auto schemaVersion = sceneArtifactSchema(environment.has_value(), hasLocalShadow, hasPlanarReflection, hasShadowGrade,
                                                 hasShadowDepthOffset, hasAmbientOcclusion, hasTemporalAntialiasing, hasScreenSpaceDiffuseGi, hasLookLut, hasDepthOfField, hasShadowCoverage, blackSkyBackground, hasShadowPcf, hasLens, hasAmbientOcclusionParams, hasShadowCascades, hasAreaLightsOrEmissive);
  appendU32LE(out, schemaVersion);
  appendU32LE(out, static_cast<std::uint32_t>(nodes.size()));
  appendU32LE(out, activeCameraIndex.has_value() ? 1U : 0U);
  appendU32LE(out, activeCameraIndex.has_value() ? static_cast<std::uint32_t>(*activeCameraIndex) : 0U);
  // In v9 the header extension word holds the environment-present flag;
  // the required selected node index follows any environment GUID.
  const std::uint32_t flags = (environment ? 1U : 0U) | (hasLocalShadow ? 2U : 0U);
  const bool lensFlagged = hasLens || hasAmbientOcclusionParams || hasShadowCascades || hasAreaLightsOrEmissive;
  const bool explicitCoverage = blackSkyBackground || hasShadowPcf || lensFlagged;
  const bool lensOrLater = hasDepthOfField || hasShadowCoverage || explicitCoverage;
  appendU32LE(out, hasAmbientOcclusion || hasTemporalAntialiasing || hasScreenSpaceDiffuseGi || hasLookLut || lensOrLater
      ? flags | (hasPlanarReflection ? 4U : 0U) | (hasShadowGrade ? 8U : 0U) | (hasShadowDepthOffset ? 16U : 0U) |
        ((hasTemporalAntialiasing || hasScreenSpaceDiffuseGi || hasLookLut || lensOrLater) && hasAmbientOcclusion ? 32U : 0U) |
        ((hasScreenSpaceDiffuseGi || hasLookLut || lensOrLater) && hasTemporalAntialiasing ? 64U : 0U) |
        ((hasLookLut || lensOrLater) && hasScreenSpaceDiffuseGi ? 128U : 0U) |
        (lensOrLater && hasLookLut ? 256U : 0U) | ((hasShadowCoverage || explicitCoverage) && hasDepthOfField ? 512U : 0U) |
        (explicitCoverage && hasShadowCoverage ? 1024U : 0U) |
        ((hasShadowPcf || lensFlagged) && blackSkyBackground ? 2048U : 0U) |
        (lensFlagged && hasShadowPcf ? 4096U : 0U) |
        (lensFlagged && hasVignette ? 8192U : 0U) |
        (lensFlagged && hasChromaticAberration ? 16384U : 0U) |
        (lensFlagged && hasAmbientOcclusionParams ? 32768U : 0U) |
        (hasShadowCascades ? 65536U : 0U) |
        (hasAreaLights ? 131072U : 0U) |
        (hasEmissiveOverride ? 262144U : 0U)
      : hasShadowDepthOffset ? flags | (hasPlanarReflection ? 4U : 0U) | (hasShadowGrade ? 8U : 0U)
      : hasShadowGrade ? flags | (hasPlanarReflection ? 4U : 0U)
      : hasPlanarReflection ? flags
      : hasLocalShadow ? (flags & 1U) : (environment ? kSceneEnvironmentSemanticVersion : 0U));
  if (environment) out.insert(out.end(), environment->bytes.begin(), environment->bytes.end());
  if (hasLocalShadow) appendU32LE(out, static_cast<std::uint32_t>(selected - nodes.begin()));
  if (hasPlanarReflection) appendU32LE(out, static_cast<std::uint32_t>(receiver - nodes.begin()));

  for (std::size_t i = 0; i < nodes.size(); ++i) {
    const ValidatedSceneNode& node = nodes[i];
    appendFloatLE(out, node.transform.positionX);
    appendFloatLE(out, node.transform.positionY);
    appendFloatLE(out, node.transform.positionZ);
    appendFloatLE(out, node.transform.eulerXRadians);
    appendFloatLE(out, node.transform.eulerYRadians);
    appendFloatLE(out, node.transform.eulerZRadians);
    appendFloatLE(out, node.transform.scaleX);
    appendFloatLE(out, node.transform.scaleY);
    appendFloatLE(out, node.transform.scaleZ);

    appendU32LE(out, node.camera.has_value() ? 1U : 0U);
    appendFloatLE(out, node.camera.has_value() ? node.camera->fovYRadians : 0.0f);
    appendFloatLE(out, node.camera.has_value() ? node.camera->nearZ : 0.0f);
    appendFloatLE(out, node.camera.has_value() ? node.camera->farZ : 0.0f);
    appendFloatLE(out, node.camera.has_value() ? node.camera->exposureCompensationEv : 0.0f);

    // Plan 0043 P4: the fog slot, record offsets 56-83.
    const DecodedCameraFog fog = node.camera.has_value() ? node.camera->fog : DecodedCameraFog{};
    appendFloatLE(out, fog.colorR);
    appendFloatLE(out, fog.colorG);
    appendFloatLE(out, fog.colorB);
    appendFloatLE(out, fog.density);
    appendFloatLE(out, fog.height);
    appendFloatLE(out, fog.heightFalloff);
    appendFloatLE(out, fog.maxOpacity);

    // Plan 0044 P4: the bloom slot, record offsets 84-91.
    const DecodedCameraBloom bloom = node.camera.has_value() ? node.camera->bloom : DecodedCameraBloom{};
    appendFloatLE(out, bloom.strength);
    appendFloatLE(out, bloom.threshold);

    appendU32LE(out, node.renderable.has_value() ? 1U : 0U);
    appendU64LE(out, node.renderable.has_value() ? node.renderable->meshAsset : 0U);

    const bool hasMaterial = node.renderable.has_value() && node.renderable->materialAsset.has_value();
    appendU32LE(out, hasMaterial ? 1U : 0U);
    appendU64LE(out, hasMaterial ? *node.renderable->materialAsset : 0U);

    appendU32LE(out, node.light.has_value() ? 1U : 0U);
    appendU32LE(out, node.light.has_value() ? static_cast<std::uint32_t>(node.light->kind) : 0U);
    appendFloatLE(out, node.light.has_value() ? node.light->colorR : 0.0f);
    appendFloatLE(out, node.light.has_value() ? node.light->colorG : 0.0f);
    appendFloatLE(out, node.light.has_value() ? node.light->colorB : 0.0f);
    appendFloatLE(out, node.light.has_value() ? node.light->intensity : 0.0f);
    appendFloatLE(out, node.light.has_value() ? node.light->range : 0.0f);

    appendU32LE(out, parents[i].has_value() ? 1U : 0U);
    appendU32LE(out, parents[i].has_value() ? static_cast<std::uint32_t>(*parents[i]) : 0U);

    // Plan 0047 P9: the node's EntityGuid, offsets 152-167, text byte order.
    out.insert(out.end(), entityGuids[i].bytes.begin(), entityGuids[i].bytes.end());
    if (hasShadowGrade) {
      const auto grade = node.camera ? node.camera->shadowGrade : DecodedCameraShadowGrade{};
      appendU32LE(out, grade.enabled ? 1U : 0U);
      appendFloatLE(out, grade.strength);
      appendFloatLE(out, grade.lower);
      appendFloatLE(out, grade.upper);
    }
    if (hasShadowDepthOffset) appendFloatLE(out, node.light ? node.light->shadowDepthOffset : 0.0f);
    if (hasAmbientOcclusion) appendU32LE(out, node.camera && node.camera->ambientOcclusion ? 1U : 0U);
    if (hasTemporalAntialiasing) appendU32LE(out, node.camera && node.camera->temporalAntialiasing ? 1U : 0U);
    if (hasScreenSpaceDiffuseGi) appendU32LE(out, node.camera && node.camera->screenSpaceDiffuseGi ? 1U : 0U);
    if (hasLookLut) {
      const auto guid = node.camera ? node.camera->lookLutAsset.value_or(AssetGuid{}) : AssetGuid{};
      out.insert(out.end(), guid.bytes.begin(), guid.bytes.end());
      appendFloatLE(out, node.camera ? node.camera->lookLutStrength : 0.0f);
    }
    if (hasDepthOfField) {
      const auto lens = node.camera ? node.camera->depthOfField : DecodedCameraDepthOfField{};
      out.push_back(static_cast<std::byte>(lens.enabled ? 1 : 0));
      appendFloatLE(out, lens.focusDistance);
      appendFloatLE(out, lens.farTransition);
      appendFloatLE(out, lens.farBlurRadius);
    }
    if (hasShadowCoverage)
      appendFloatLE(out, node.light ? node.light->shadowWidth : kDefaultDirectionalShadowWidth);
    if (hasShadowPcf) appendU32LE(out, node.light && node.light->shadowPcf ? 1U : 0U);
    if (hasVignette) {
      const auto lens = node.camera ? node.camera->lens : DecodedCameraLens{};
      out.push_back(static_cast<std::byte>(lens.vignetteRounded ? 1 : 0));
      appendFloatLE(out, lens.vignetteIntensity);
      appendFloatLE(out, lens.vignetteSmoothness);
      appendFloatLE(out, lens.vignetteRoundness);
    }
    if (hasChromaticAberration) {
      const auto lens = node.camera ? node.camera->lens : DecodedCameraLens{};
      appendFloatLE(out, lens.chromaticAberrationIntensity);
    }
    if (hasAmbientOcclusionParams) {
      const auto aoParams = node.camera ? node.camera->ambientOcclusionParams : DecodedCameraAmbientOcclusion{};
      appendFloatLE(out, aoParams.intensity);
      appendFloatLE(out, aoParams.radius);
      appendFloatLE(out, aoParams.maxRadiusPixels);
    }
    if (hasShadowCascades) {
      appendFloatLE(out, node.light ? node.light->shadowCascadeDistance : 0.0f);
    }
    if (hasAreaLights) {
      const bool isArea = node.light && node.light->kind == DecodedLightKind::Area;
      appendFloatLE(out, isArea ? node.light->areaWidth : 0.0f);
      appendFloatLE(out, isArea ? node.light->areaHeight : 0.0f);
      appendU32LE(out, isArea && node.light->areaTwoSided ? 1U : 0U);
      appendU32LE(out, isArea ? static_cast<std::uint32_t>(node.light->areaMode) : 0U);
    }
    if (hasEmissiveOverride) {
      const auto em = node.renderable ? node.renderable->emissiveOverride : DecodedRenderableEmissive{};
      appendU32LE(out, em.enabled ? 1U : 0U);
      appendFloatLE(out, em.colorR);
      appendFloatLE(out, em.colorG);
      appendFloatLE(out, em.colorB);
    }
  }

  return out;
}

atlantis::Result<DecodedSceneArtifact, SceneArtifactDecodeError> decodeSceneArtifact(
    const std::vector<std::byte>& bytes) {
  using ResultT = atlantis::Result<DecodedSceneArtifact, SceneArtifactDecodeError>;

  if (bytes.size() < kSceneArtifactHeaderSizeBytes) return ResultT::Err(SceneArtifactDecodeError::TooSmallForHeader);

  for (std::size_t i = 0; i < kMagic.size(); ++i) {
    if (bytes[i] != static_cast<std::byte>(kMagic[i])) return ResultT::Err(SceneArtifactDecodeError::BadMagic);
  }

  const std::uint32_t schemaVersion = readU32LE(bytes.data() + 4);
  const std::uint32_t extension = readU32LE(bytes.data() + 20);
  // ADR 0234 D1. Only v18 implies a width field in every node record.
  const bool areaEmissiveVersion = schemaVersion == kSceneAreaLightEmissiveArtifactSchemaVersion;
  const bool hasAreaLights = areaEmissiveVersion && (extension & 131072U) != 0;
  const bool hasEmissiveOverride = areaEmissiveVersion && (extension & 262144U) != 0;
  const bool shadowCascadesVersion = schemaVersion == kSceneShadowCascadesArtifactSchemaVersion;
  const bool hasShadowCascades = (shadowCascadesVersion || areaEmissiveVersion) && (extension & 65536U) != 0;
  const bool aoParamsVersion = schemaVersion == kSceneAmbientOcclusionParamsArtifactSchemaVersion;
  const bool hasAmbientOcclusionParams =
      (aoParamsVersion || shadowCascadesVersion || areaEmissiveVersion) && (extension & 32768U) != 0;
  const bool cameraLensVersion = schemaVersion == kSceneLensArtifactSchemaVersion;
  const bool lensFlaggedVersion =
      cameraLensVersion || aoParamsVersion || shadowCascadesVersion || areaEmissiveVersion;
  const bool hasVignette = lensFlaggedVersion && (extension & 8192U) != 0;
  const bool hasChromaticAberration = lensFlaggedVersion && (extension & 16384U) != 0;
  const bool hasShadowPcf = schemaVersion == kSceneShadowPcfArtifactSchemaVersion ||
      (lensFlaggedVersion && (extension & 4096U) != 0);
  const bool blackSkyVersion = schemaVersion == kSceneBlackSkyArtifactSchemaVersion;
  const bool explicitCoverage =
      blackSkyVersion || schemaVersion == kSceneShadowPcfArtifactSchemaVersion || lensFlaggedVersion;
  const bool coverageVersion = schemaVersion == kSceneShadowCoverageArtifactSchemaVersion;
  const bool hasShadowCoverage = coverageVersion || (explicitCoverage && (extension & 1024U) != 0);
  const bool lensVersion = schemaVersion == kSceneDepthOfFieldArtifactSchemaVersion;
  const bool lensOrLater = lensVersion || coverageVersion || explicitCoverage;
  const bool hasDepthOfField = lensVersion || ((coverageVersion || explicitCoverage) && (extension & 512U) != 0);
  const bool lutVersion = schemaVersion == kSceneLookLutArtifactSchemaVersion;
  const bool hasLookLut = lutVersion || (lensOrLater && (extension & 256U) != 0);
  const bool giVersion = schemaVersion == kSceneScreenSpaceDiffuseGiArtifactSchemaVersion;
  const bool hasScreenSpaceDiffuseGi = giVersion || ((lutVersion || lensOrLater) && (extension & 128U) != 0);
  const bool temporalVersion = schemaVersion == kSceneTemporalAntialiasingArtifactSchemaVersion;
  const bool hasTemporalAntialiasing = temporalVersion || ((giVersion || lutVersion || lensOrLater) && (extension & 64U) != 0);
  const bool aoVersion = schemaVersion == kSceneAmbientOcclusionArtifactSchemaVersion;
  const bool hasAmbientOcclusion = aoVersion || ((temporalVersion || giVersion || lutVersion || lensOrLater) && (extension & 32U) != 0);
  const bool depthOffsetVersion = schemaVersion == kSceneShadowDepthOffsetArtifactSchemaVersion;
  const bool hasShadowDepthOffset = depthOffsetVersion || ((aoVersion || temporalVersion || giVersion || lutVersion || lensOrLater) && (extension & 16U) != 0);
  const bool shadowGradeVersion = schemaVersion == kSceneShadowGradeArtifactSchemaVersion;
  const bool extendedFlags = shadowGradeVersion || depthOffsetVersion || aoVersion || temporalVersion || giVersion || lutVersion || lensOrLater;
  const bool hasShadowGrade = shadowGradeVersion || (extendedFlags && (extension & 8U) != 0);
  const bool planarVersion = schemaVersion == kScenePlanarReflectionArtifactSchemaVersion;
  const bool hasPlanarReflection = planarVersion || (extendedFlags && (extension & 4U) != 0);
  const bool localShadowVersion = schemaVersion == kSceneLocalShadowArtifactSchemaVersion;
  const bool hasLocalShadow = localShadowVersion || ((planarVersion || extendedFlags) && (extension & 2U) != 0);
  const bool environmentVersion = schemaVersion == kSceneEnvironmentArtifactSchemaVersion;
  const bool hasEnvironment = environmentVersion || ((localShadowVersion || planarVersion || extendedFlags) && (extension & 1U) != 0);
  if ((!extendedFlags && !planarVersion && !localShadowVersion && !environmentVersion && schemaVersion != kSceneArtifactSchemaVersion) ||
      (environmentVersion && extension != kSceneEnvironmentSemanticVersion) ||
      (localShadowVersion && extension > 1U) || (planarVersion && extension > 3U) || (shadowGradeVersion && extension > 7U) ||
      (depthOffsetVersion && extension > 15U) || (aoVersion && extension > 31U) ||
      (temporalVersion && extension > 63U) || (giVersion && extension > 127U) || (lutVersion && extension > 255U) ||
      (lensVersion && extension > 511U) || (coverageVersion && extension > 1023U) || (blackSkyVersion && extension > 2047U) ||
      (schemaVersion == kSceneShadowPcfArtifactSchemaVersion && extension > 4095U) ||
      (cameraLensVersion && (extension > 32767U || (!hasVignette && !hasChromaticAberration))) ||
      (aoParamsVersion && (extension > 65535U || !hasAmbientOcclusionParams)) ||
      (shadowCascadesVersion && (extension > 131071U || !hasShadowCascades)) ||
      (areaEmissiveVersion && (extension > 524287U || (!hasAreaLights && !hasEmissiveOverride)))) {
    return ResultT::Err(SceneArtifactDecodeError::UnknownSchemaVersion);
  }

  const std::uint32_t nodeCount = readU32LE(bytes.data() + 8);
  const std::uint32_t hasActiveCameraFlag = readU32LE(bytes.data() + 12);
  const std::uint32_t activeCameraIndexRaw = readU32LE(bytes.data() + 16);
  const auto localShadowOffset = kSceneArtifactHeaderSizeBytes + (hasEnvironment ? GuidBytes{}.size() : 0);
  const auto planarReflectionOffset = localShadowOffset + (hasLocalShadow ? 4 : 0);
  const auto headerSize = planarReflectionOffset + (hasPlanarReflection ? 4 : 0);

  // Step 3: EmptyScene, re-checked independently of the cooker.
  if (nodeCount == 0) return ResultT::Err(SceneArtifactDecodeError::EmptyScene);

  // Step 4: bound before allocating -- never trust a declared count
  // enough to allocate on its word alone.
  if (nodeCount > kMaxSceneArtifactNodeCount) return ResultT::Err(SceneArtifactDecodeError::NodeCountOutOfRange);

  const auto recordSize = kSceneArtifactNodeRecordSizeBytes + (hasShadowGrade ? 16 : 0) +
      (hasShadowDepthOffset ? 4 : 0) + (hasAmbientOcclusion ? 4 : 0) + (hasTemporalAntialiasing ? 4 : 0) + (hasScreenSpaceDiffuseGi ? 4 : 0);
  const auto lookLutBytes = hasLookLut ? 20U : 0U;
  const auto dofBytes = hasDepthOfField ? 13U : 0U;
  const auto pcfBytes = hasShadowPcf ? 4U : 0U;
  const auto vignetteBytes = hasVignette ? 13U : 0U;
  const auto caBytes = hasChromaticAberration ? 4U : 0U;
  const auto aoParamsBytes = hasAmbientOcclusionParams ? 12U : 0U;
  const auto cascadesBytes = hasShadowCascades ? 4U : 0U;
  const auto areaBytes = hasAreaLights ? 16U : 0U;
  const auto emissiveBytes = hasEmissiveOverride ? 16U : 0U;
  const auto stride = recordSize + lookLutBytes + dofBytes + (hasShadowCoverage ? 4U : 0U) + pcfBytes + vignetteBytes +
                      caBytes + aoParamsBytes + cascadesBytes + areaBytes + emissiveBytes;
  const std::uint64_t expectedSize =
      static_cast<std::uint64_t>(headerSize) +
      static_cast<std::uint64_t>(nodeCount) * stride;
  if (static_cast<std::uint64_t>(bytes.size()) != expectedSize) {
    return ResultT::Err(SceneArtifactDecodeError::SizeMismatch);
  }

  DecodedSceneArtifact decoded;
  decoded.blackSkyBackground = blackSkyVersion || ((schemaVersion == kSceneShadowPcfArtifactSchemaVersion || lensFlaggedVersion) && (extension & 2048U) != 0);
  if (hasEnvironment) {
    GuidBytes bytesFromHeader{};
    std::copy_n(bytes.data() + kSceneArtifactHeaderSizeBytes, bytesFromHeader.size(), bytesFromHeader.begin());
    const auto environment = assetGuidFromBytes(bytesFromHeader);
    if (environment.isErr()) return ResultT::Err(SceneArtifactDecodeError::InvalidEnvironmentGuid);
    decoded.environment = environment.value();
  }
  decoded.nodes.reserve(nodeCount);
  decoded.parents.reserve(nodeCount);

  // Step 5: per-node decode -- structural (parent index range) and
  // finite-value checks.
  for (std::uint32_t i = 0; i < nodeCount; ++i) {
    const std::byte* record =
        bytes.data() + headerSize + static_cast<std::size_t>(i) * stride;

    ValidatedSceneNode node;
    node.transform.positionX = readFloatLE(record + 0);
    node.transform.positionY = readFloatLE(record + 4);
    node.transform.positionZ = readFloatLE(record + 8);
    node.transform.eulerXRadians = readFloatLE(record + 12);
    node.transform.eulerYRadians = readFloatLE(record + 16);
    node.transform.eulerZRadians = readFloatLE(record + 20);
    node.transform.scaleX = readFloatLE(record + 24);
    node.transform.scaleY = readFloatLE(record + 28);
    node.transform.scaleZ = readFloatLE(record + 32);

    const float transformFloats[9] = {node.transform.positionX, node.transform.positionY, node.transform.positionZ,
                                       node.transform.eulerXRadians, node.transform.eulerYRadians,
                                       node.transform.eulerZRadians, node.transform.scaleX, node.transform.scaleY,
                                       node.transform.scaleZ};
    for (float value : transformFloats) {
      if (!std::isfinite(value)) return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
    }

    const std::uint32_t hasCameraFlag = readU32LE(record + 36);
    const float fovY = readFloatLE(record + 40);
    const float nearZ = readFloatLE(record + 44);
    const float farZ = readFloatLE(record + 48);
    const float exposureEv = readFloatLE(record + 52);
    // Plan 0043 P4: the fog slot (56-83), re-checked here like exposure,
    // never trusting the cooker; ignored when there is no camera.
    DecodedCameraFog fog;
    fog.colorR = readFloatLE(record + 56);
    fog.colorG = readFloatLE(record + 60);
    fog.colorB = readFloatLE(record + 64);
    fog.density = readFloatLE(record + 68);
    fog.height = readFloatLE(record + 72);
    fog.heightFalloff = readFloatLE(record + 76);
    fog.maxOpacity = readFloatLE(record + 80);
    // Plan 0044 P4: the bloom slot (84-91), re-checked the same way.
    DecodedCameraBloom bloom;
    bloom.strength = readFloatLE(record + 84);
    bloom.threshold = readFloatLE(record + 88);
    if (hasCameraFlag != 0) {
      if (!std::isfinite(fovY) || !std::isfinite(nearZ) || !std::isfinite(farZ) || !std::isfinite(exposureEv) ||
          exposureEv < kExposureCompensationEvMin || exposureEv > kExposureCompensationEvMax ||
          !isValidCameraFog(fog) || !isValidCameraBloom(bloom)) {
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      }
      DecodedCamera camera;
      camera.fovYRadians = fovY;
      camera.nearZ = nearZ;
      camera.farZ = farZ;
      camera.exposureCompensationEv = exposureEv;
      camera.fog = fog;
      camera.bloom = bloom;
      node.camera = camera;
    }

    if (hasShadowGrade) {
      const auto* gradeSlot = record + kSceneArtifactNodeRecordSizeBytes;
      const auto mode = readU32LE(gradeSlot);
      const DecodedCameraShadowGrade grade{mode == 1, readFloatLE(gradeSlot + 4),
                                          readFloatLE(gradeSlot + 8), readFloatLE(gradeSlot + 12)};
      if (mode > 1 || !isValidCameraShadowGrade(grade) || (!node.camera && !grade.isDefault()))
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      if (node.camera) node.camera->shadowGrade = grade;
    }

    const std::uint32_t hasRenderableFlag = readU32LE(record + 92);
    const std::uint64_t meshAssetId = readU64LE(record + 96);

    const std::uint32_t hasMaterialFlag = readU32LE(record + 104);
    const std::uint64_t materialAssetId = readU64LE(record + 108);
    // Plan 0018 Section P7: independent, never-trust-the-cooker check --
    // a material reference with no renderable is a structurally
    // impossible combination this grammar can never author, but decode
    // must reject it explicitly, not silently ignore it.
    if (hasMaterialFlag != 0 && hasRenderableFlag == 0) {
      return ResultT::Err(SceneArtifactDecodeError::MaterialWithoutRenderable);
    }

    if (hasRenderableFlag != 0) {
      node.renderable = DecodedRenderable{meshAssetId,
                                          hasMaterialFlag != 0 ? std::optional<AssetId>(materialAssetId)
                                                               : std::optional<AssetId>(std::nullopt),
                                          DecodedRenderableEmissive{}};
    }

    // Spec 0019 D3/P4: light slot, inserted after material, before
    // parent -- independently re-validated here, never trusting the
    // cooker (parseSceneSource()'s own already-performed check).
    const std::uint32_t hasLightFlag = readU32LE(record + 116);
    const std::uint32_t lightKindRaw = readU32LE(record + 120);
    const float colorR = readFloatLE(record + 124);
    const float colorG = readFloatLE(record + 128);
    const float colorB = readFloatLE(record + 132);
    const float intensity = readFloatLE(record + 136);
    const float range = readFloatLE(record + 140);
    if (hasLightFlag != 0) {
      const bool validKind = lightKindRaw == 0 || lightKindRaw == 1 || (hasAreaLights && lightKindRaw == 2);
      if (!validKind) return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      const bool needsRange = lightKindRaw == 1 || lightKindRaw == 2;
      if (!std::isfinite(colorR) || colorR < 0.0f || colorR > 1.0f || !std::isfinite(colorG) || colorG < 0.0f ||
          colorG > 1.0f || !std::isfinite(colorB) || colorB < 0.0f || colorB > 1.0f || !std::isfinite(intensity) ||
          intensity < 0.0f || (needsRange && (!std::isfinite(range) || range <= 0.0f)) ||
          (!needsRange && range != 0.0f)) {
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      }
      const DecodedLightKind kind = lightKindRaw == 0   ? DecodedLightKind::Directional
                                    : lightKindRaw == 1 ? DecodedLightKind::Point
                                                        : DecodedLightKind::Area;
      node.light = DecodedLight{kind, colorR, colorG, colorB, intensity, needsRange ? range : 0.0f};
    }

    if (hasShadowDepthOffset) {
      const float offset = readFloatLE(record + kSceneArtifactNodeRecordSizeBytes + (hasShadowGrade ? 16 : 0));
      if (!isValidDirectionalShadowDepthOffset(offset, node.light && node.light->kind == DecodedLightKind::Directional) ||
          (!hasShadowCoverage && offset > kLegacyMaxDirectionalShadowDepthOffset))
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      if (node.light) node.light->shadowDepthOffset = offset;
    }

    if (hasAmbientOcclusion) {
      const auto flag = readU32LE(record + recordSize - 4 - (hasTemporalAntialiasing ? 4 : 0) - (hasScreenSpaceDiffuseGi ? 4 : 0));
      if (flag > 1U || (flag != 0U && !node.camera)) return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      if (node.camera) node.camera->ambientOcclusion = flag != 0U;
    }
    if (hasTemporalAntialiasing) {
      const auto flag = readU32LE(record + recordSize - (hasScreenSpaceDiffuseGi ? 8 : 4));
      if (flag > 1U || (flag != 0U && !node.camera)) return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      if (node.camera) node.camera->temporalAntialiasing = flag != 0U;
    }
    if (hasScreenSpaceDiffuseGi) {
      const auto flag = readU32LE(record + recordSize - 4);
      if (flag > 1U || (flag != 0U && !node.camera)) return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      if (node.camera) node.camera->screenSpaceDiffuseGi = flag != 0U;
    }

    if (hasLookLut) {
      GuidBytes guid{};
      std::copy_n(record + recordSize, guid.size(), guid.begin());
      const float strength = readFloatLE(record + recordSize + guid.size());
      if (!std::isfinite(strength) || strength < 0.0f || strength > 1.0f ||
          (!node.camera && (guid != GuidBytes{} || std::bit_cast<std::uint32_t>(strength) != 0))) {
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      }
      if (node.camera) {
        if (guid != GuidBytes{}) {
          const auto asset = assetGuidFromBytes(guid);
          if (asset.isErr()) return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
          node.camera->lookLutAsset = asset.value();
        }
        node.camera->lookLutStrength = strength;
      }
    }

    if (hasDepthOfField) {
      const auto* slot = record + recordSize + lookLutBytes;
      const auto mode = std::to_integer<unsigned>(slot[0]);
      const DecodedCameraDepthOfField lens{mode == 1, readFloatLE(slot + 1),
                                          readFloatLE(slot + 5), readFloatLE(slot + 9)};
      if (mode > 1 || !lens.isValid() || (!node.camera && !lens.isDefault()))
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      if (node.camera) node.camera->depthOfField = lens;
    }

    if (hasShadowCoverage) {
      const float width = readFloatLE(record + recordSize + lookLutBytes + dofBytes);
      if (!isValidDirectionalShadowWidth(width, node.light && node.light->kind == DecodedLightKind::Directional))
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      if (node.light) node.light->shadowWidth = width;
    }
    if (hasShadowPcf) {
      const auto enabled = readU32LE(record + recordSize + lookLutBytes + dofBytes + (hasShadowCoverage ? 4U : 0U));
      if (enabled > 1U || (enabled && (!node.light || node.light->kind != DecodedLightKind::Directional)))
        return ResultT::Err(SceneArtifactDecodeError::UnknownSchemaVersion);
      if (node.light) node.light->shadowPcf = enabled != 0;
    }
    if (hasVignette) {
      const auto* slot = record + recordSize + lookLutBytes + dofBytes + (hasShadowCoverage ? 4U : 0U) + pcfBytes;
      const auto rounded = std::to_integer<unsigned>(slot[0]);
      DecodedCameraLens lens;
      lens.vignetteRounded = rounded == 1;
      lens.vignetteIntensity = readFloatLE(slot + 1);
      lens.vignetteSmoothness = readFloatLE(slot + 5);
      lens.vignetteRoundness = readFloatLE(slot + 9);
      if (rounded > 1 || !lens.isVignetteValid() || (!node.camera && !lens.isVignetteDefault()))
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      if (node.camera) {
        node.camera->lens.vignetteRounded = lens.vignetteRounded;
        node.camera->lens.vignetteIntensity = lens.vignetteIntensity;
        node.camera->lens.vignetteSmoothness = lens.vignetteSmoothness;
        node.camera->lens.vignetteRoundness = lens.vignetteRoundness;
      }
    }
    if (hasChromaticAberration) {
      const float ca =
          readFloatLE(record + recordSize + lookLutBytes + dofBytes + (hasShadowCoverage ? 4U : 0U) + pcfBytes + vignetteBytes);
      DecodedCameraLens check;
      check.chromaticAberrationIntensity = ca;
      if (!check.isChromaticAberrationValid() || (!node.camera && !check.isChromaticAberrationDefault()))
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      if (node.camera) node.camera->lens.chromaticAberrationIntensity = ca;
    }
    if (hasAmbientOcclusionParams) {
      const auto* slot = record + recordSize + lookLutBytes + dofBytes + (hasShadowCoverage ? 4U : 0U) + pcfBytes +
                         vignetteBytes + caBytes;
      const DecodedCameraAmbientOcclusion aoParams{readFloatLE(slot), readFloatLE(slot + 4), readFloatLE(slot + 8)};
      if (!aoParams.isValid() || (!node.camera && !aoParams.isDefault()))
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      if (node.camera) node.camera->ambientOcclusionParams = aoParams;
    }
    if (hasShadowCascades) {
      const float dist = readFloatLE(record + recordSize + lookLutBytes + dofBytes + (hasShadowCoverage ? 4U : 0U) +
                                     pcfBytes + vignetteBytes + caBytes + aoParamsBytes);
      if (!isValidDirectionalShadowCascadeDistance(dist, node.light && node.light->kind == DecodedLightKind::Directional))
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      if (node.light) node.light->shadowCascadeDistance = dist;
    }
    if (hasAreaLights) {
      const auto* slot = record + recordSize + lookLutBytes + dofBytes + (hasShadowCoverage ? 4U : 0U) +
                         pcfBytes + vignetteBytes + caBytes + aoParamsBytes + cascadesBytes;
      const float w = readFloatLE(slot);
      const float h = readFloatLE(slot + 4);
      const std::uint32_t twoSidedRaw = readU32LE(slot + 8);
      const std::uint32_t modeRaw = readU32LE(slot + 12);
      const bool isArea = node.light && node.light->kind == DecodedLightKind::Area;
      if (twoSidedRaw > 1U || modeRaw > static_cast<std::uint32_t>(DecodedAreaEmissionMode::DirectOnly)) {
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      }
      if (isArea) {
        node.light->areaWidth = w;
        node.light->areaHeight = h;
        node.light->areaTwoSided = twoSidedRaw != 0U;
        node.light->areaMode = static_cast<DecodedAreaEmissionMode>(modeRaw);
        if (!node.light->hasValidAreaFields()) return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      } else if (std::bit_cast<std::uint32_t>(w) != 0U || std::bit_cast<std::uint32_t>(h) != 0U ||
                 twoSidedRaw != 0U || modeRaw != 0U) {
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      }
    }
    if (hasEmissiveOverride) {
      const auto* slot = record + recordSize + lookLutBytes + dofBytes + (hasShadowCoverage ? 4U : 0U) +
                         pcfBytes + vignetteBytes + caBytes + aoParamsBytes + cascadesBytes + areaBytes;
      const std::uint32_t enabledRaw = readU32LE(slot);
      const DecodedRenderableEmissive em{enabledRaw == 1U, readFloatLE(slot + 4), readFloatLE(slot + 8),
                                         readFloatLE(slot + 12)};
      if (enabledRaw > 1U || !em.isValid() || (!node.renderable && !em.isDefault())) {
        return ResultT::Err(SceneArtifactDecodeError::NonFiniteValue);
      }
      if (node.renderable) node.renderable->emissiveOverride = em;
    }

    const std::uint32_t hasParentFlag = readU32LE(record + 144);
    const std::uint32_t parentIndex = readU32LE(record + 148);
    std::optional<std::size_t> parent;
    if (hasParentFlag != 0) {
      if (parentIndex >= nodeCount) return ResultT::Err(SceneArtifactDecodeError::OutOfRangeParentIndex);
      parent = parentIndex;
    }

    // Plan 0047 P9: the node's EntityGuid, never trusting the cooker's own
    // nil/duplicate checks.
    GuidBytes entityGuidBytes{};
    std::copy(record + 152, record + 168, entityGuidBytes.begin());
    const auto entityGuid = entityGuidFromBytes(entityGuidBytes);
    if (entityGuid.isErr()) return ResultT::Err(SceneArtifactDecodeError::NilEntityGuid);

    decoded.nodes.push_back(std::move(node));
    decoded.parents.push_back(parent);
    decoded.entityGuids.push_back(entityGuid.value());
  }

  {
    std::vector<EntityGuid> sorted = decoded.entityGuids;
    std::sort(sorted.begin(), sorted.end());
    if (std::adjacent_find(sorted.begin(), sorted.end()) != sorted.end()) {
      return ResultT::Err(SceneArtifactDecodeError::DuplicateEntityGuid);
    }
  }

  // Spec 0019 D3/finding 4: the light-count cap, independently
  // re-counted here -- never trusting the cooker's own already-performed
  // check.
  {
    std::uint32_t directionalCount = 0;
    std::uint32_t pointCount = 0;
    std::uint32_t areaCount = 0;
    for (const auto& node : decoded.nodes) {
      if (!node.light.has_value()) continue;
      if (node.light->kind == DecodedLightKind::Directional) {
        ++directionalCount;
      } else if (node.light->kind == DecodedLightKind::Point) {
        ++pointCount;
      } else {
        ++areaCount;
      }
    }
    if (directionalCount > 1 || pointCount > kMaxPointLightsPerScene || areaCount > kMaxAreaLightsPerScene) {
      return ResultT::Err(SceneArtifactDecodeError::TooManyLights);
    }
  }

  // Step 6: cycle re-check, array-index-based -- safe now that every
  // parent index above is already confirmed in range.
  if (hasCycleByIndex(decoded.parents)) return ResultT::Err(SceneArtifactDecodeError::CyclicParent);

  // Step 7: active-camera range and Camera-presence check.
  if (hasActiveCameraFlag != 0) {
    if (activeCameraIndexRaw >= nodeCount) {
      return ResultT::Err(SceneArtifactDecodeError::OutOfRangeActiveCameraIndex);
    }
    if (!decoded.nodes[activeCameraIndexRaw].camera.has_value()) {
      return ResultT::Err(SceneArtifactDecodeError::ActiveCameraMissingCamera);
    }
    decoded.activeCameraIndex = activeCameraIndexRaw;
  }

  if (hasShadowPcf && !std::ranges::any_of(decoded.nodes, [](const auto& node) {
        return node.light && node.light->shadowPcf;
      }))
    return ResultT::Err(SceneArtifactDecodeError::UnknownSchemaVersion);
  if (hasShadowCascades && !std::ranges::any_of(decoded.nodes, [](const auto& node) {
        return node.light && node.light->shadowCascadeDistance != 0.0f;
      }))
    return ResultT::Err(SceneArtifactDecodeError::UnknownSchemaVersion);
  if (hasShadowCoverage && !std::ranges::any_of(decoded.nodes, [](const auto& node) {
        return node.light && node.light->needsShadowCoverageVersion();
      }))
    return ResultT::Err(SceneArtifactDecodeError::UnknownSchemaVersion);
  if (hasAreaLights && !std::ranges::any_of(decoded.nodes, [](const auto& node) {
        return node.light && node.light->kind == DecodedLightKind::Area;
      }))
    return ResultT::Err(SceneArtifactDecodeError::UnknownSchemaVersion);
  if (hasEmissiveOverride && !std::ranges::any_of(decoded.nodes, [](const auto& node) {
        return node.renderable && !node.renderable->emissiveOverride.isDefault();
      }))
    return ResultT::Err(SceneArtifactDecodeError::UnknownSchemaVersion);

  if (hasLocalShadow) {
    const auto selected = readU32LE(bytes.data() + localShadowOffset);
    if (selected >= nodeCount || !decoded.nodes[selected].light ||
        decoded.nodes[selected].light->kind != DecodedLightKind::Point) {
      return ResultT::Err(SceneArtifactDecodeError::InvalidLocalShadowSelection);
    }
    decoded.nodes[selected].light->castLocalShadow = true;
    decoded.localShadowLightIndex = selected;
  }
  if (hasPlanarReflection) {
    const auto index = readU32LE(bytes.data() + planarReflectionOffset);
    if (index >= decoded.nodes.size() || !decoded.nodes[index].renderable ||
        !decoded.nodes[index].renderable->materialAsset) {
      return ResultT::Err(SceneArtifactDecodeError::MaterialWithoutRenderable);
    }
    decoded.nodes[index].planarReflection = true;
    decoded.planarReflectionIndex = index;
  }

  // Spec 0074: keep prior artifact errors ahead of these enforcement repairs;
  // among new defects, declaration order wins, then exclusivity within a node.
  for (const auto& node : decoded.nodes) {
    const unsigned componentCount = static_cast<unsigned>(node.camera.has_value()) +
                                    static_cast<unsigned>(node.renderable.has_value()) +
                                    static_cast<unsigned>(node.light.has_value());
    if (componentCount > 1) return ResultT::Err(SceneArtifactDecodeError::ConflictingComponents);
    if (node.renderable.has_value() &&
        (node.renderable->meshAsset == 0 ||
         (node.renderable->materialAsset.has_value() && *node.renderable->materialAsset == 0))) {
      return ResultT::Err(SceneArtifactDecodeError::ZeroAssetReference);
    }
  }

  return ResultT::Ok(std::move(decoded));
}

}  // namespace atlantis::asset_system

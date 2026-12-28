#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/errors.h>
#include <atlantis/asset_system/scene_types.h>
#include <atlantis/result.h>

#include <algorithm>
#include <cstddef>
#include <optional>
#include <string>
#include <vector>

namespace atlantis::asset_system {

struct ValidatedSceneNode {
  DecodedTransform transform;
  std::optional<DecodedCamera> camera;
  std::optional<DecodedRenderable> renderable;
  std::optional<DecodedLight> light;  // Spec 0019 D3
  bool planarReflection = false;
};

class ValidatedSceneData;
struct CookedScene;  // cook_scene.h (Plan 0065 P1)

// Forward-declared here so ValidatedSceneData's own friend declaration
// below can name them -- the real definitions live in decode_scene.h,
// which this header is deliberately not included from (nothing here
// needs the rest of that header's own declarations). Plan 0065 P1: the
// two overloads of the one decoder, from files and from memory.
[[nodiscard]] atlantis::Result<ValidatedSceneData, SceneArtifactDecodeError> decodeScene(
    const std::string& artifactPath, const std::string& metadataPath);
[[nodiscard]] atlantis::Result<ValidatedSceneData, SceneArtifactDecodeError> decodeScene(const CookedScene& cooked);

// Plan 0015 Section D2 / ADR-0053 (including its own Human Review
// Correction, 2026-08-23): encapsulated so "fully validated" is a
// type-level guarantee, not a caller convention -- reusing the exact
// pattern atlantis::world::EntityId already established. Every
// structural field private; the only non-default constructor private,
// callable only by decodeScene() (a friend relationship, matching
// EntityId's own friend class World) -- the SOLE privileged entry
// point in this entire codebase, with no test-only exception of any
// kind. Public surface is read-only accessors only -- no setter, no
// mutable reference, no mutable iterator. NO public default
// constructor -- deleted, not merely omitted, so a caller's own
// attempt to default-construct one is a named compiler error. A
// zero-node scene is not representable by this type at all;
// decodeScene() itself never succeeds with one (see
// cook_scene.h/decode_scene.h's own EmptyScene condition) -- there is
// no "empty but valid" instance to represent. A prior revision of this
// header briefly added a second, test-only friend
// (ValidatedSceneDataTestAccess) so tests/world/scene_instantiation_tests.cpp
// could construct arbitrary instances directly; a subsequent review
// round removed it as a genuine invariant weakening -- that test file
// now goes through the real, public cookScene() -> decodeScene() path
// exclusively, like every other consumer.
class ValidatedSceneData {
 public:
  ValidatedSceneData() = delete;

  [[nodiscard]] std::size_t nodeCount() const noexcept { return nodes_.size(); }
  [[nodiscard]] const ValidatedSceneNode& node(std::size_t index) const noexcept { return nodes_[index]; }
  [[nodiscard]] std::optional<std::size_t> parentOf(std::size_t index) const noexcept { return parents_[index]; }
  [[nodiscard]] std::optional<std::size_t> activeCameraIndex() const noexcept { return activeCameraIndex_; }
  [[nodiscard]] bool blackSkyBackground() const noexcept { return blackSkyBackground_; }
  [[nodiscard]] std::optional<AssetGuid> environment() const noexcept { return environment_; }
  [[nodiscard]] std::optional<std::size_t> localShadowLightIndex() const noexcept { return localShadowLightIndex_; }
  [[nodiscard]] std::optional<std::size_t> planarReflectionIndex() const noexcept { return planarReflectionIndex_; }
  [[nodiscard]] bool hasShadowPcf() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) { return node.light && node.light->shadowPcf; });
  }
  [[nodiscard]] bool hasShadowCascades() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) { return node.light && node.light->shadowCascadeDistance != 0.0f; });
  }
  [[nodiscard]] bool hasAreaLightsOrEmissiveOverride() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) {
      return (node.light && node.light->kind == DecodedLightKind::Area) ||
             (node.renderable && !node.renderable->emissiveOverride.isDefault());
    });
  }
  [[nodiscard]] bool hasShadowCoverage() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) {
      return node.light && node.light->needsShadowCoverageVersion();
    });
  }
  [[nodiscard]] bool hasShadowDepthOffset() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) { return node.light && node.light->shadowDepthOffset != 0.0f; });
  }
  [[nodiscard]] bool hasAmbientOcclusion() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) { return node.camera && node.camera->ambientOcclusion; });
  }
  [[nodiscard]] bool hasTemporalAntialiasing() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) { return node.camera && node.camera->temporalAntialiasing; });
  }
  [[nodiscard]] bool hasScreenSpaceDiffuseGi() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) { return node.camera && node.camera->screenSpaceDiffuseGi; });
  }
  [[nodiscard]] bool hasDepthOfFieldSettings() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) {
      return node.camera && !node.camera->depthOfField.isDefault();
    });
  }
  [[nodiscard]] bool hasLensSettings() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) {
      return node.camera && !node.camera->lens.isDefault();
    });
  }
  [[nodiscard]] bool hasAmbientOcclusionParams() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) {
      return node.camera && !node.camera->ambientOcclusionParams.isDefault();
    });
  }
  [[nodiscard]] bool hasLookLutSettings() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) {
      return node.camera && node.camera->hasLookLutSettings();
    });
  }
  [[nodiscard]] bool hasShadowGrade() const noexcept {
    return std::ranges::any_of(nodes_, [](const auto& node) { return node.camera && !node.camera->shadowGrade.isDefault(); });
  }
  // Plan 0047 P17 (ADR-0097 D5): the node's persistent identity. Decoding
  // guarantees one per node, non-nil and unique within the scene.
  [[nodiscard]] const EntityGuid& entityGuid(std::size_t index) const noexcept { return entityGuids_[index]; }

  // Copy/move: defaulted -- nothing on the public surface can mutate an
  // instance, so a copy or a moved-from/to pair are each independently
  // valid by construction; no special handling is needed or written.
  ValidatedSceneData(const ValidatedSceneData&) = default;
  ValidatedSceneData(ValidatedSceneData&&) noexcept = default;
  ValidatedSceneData& operator=(const ValidatedSceneData&) = default;
  ValidatedSceneData& operator=(ValidatedSceneData&&) noexcept = default;

 private:
  friend atlantis::Result<ValidatedSceneData, SceneArtifactDecodeError> decodeScene(const std::string&,
                                                                                      const std::string&);
  friend atlantis::Result<ValidatedSceneData, SceneArtifactDecodeError> decodeScene(const CookedScene&);

  ValidatedSceneData(std::vector<ValidatedSceneNode> nodes, std::vector<std::optional<std::size_t>> parents,
                      std::optional<std::size_t> activeCameraIndex, std::vector<EntityGuid> entityGuids,
                      std::optional<AssetGuid> environment = {}, std::optional<std::size_t> localShadowLightIndex = {},
                      std::optional<std::size_t> planarReflectionIndex = {}, bool blackSkyBackground = false)
      : nodes_(std::move(nodes)),
        parents_(std::move(parents)),
        activeCameraIndex_(activeCameraIndex),
        environment_(environment), blackSkyBackground_(blackSkyBackground),
        localShadowLightIndex_(localShadowLightIndex), planarReflectionIndex_(planarReflectionIndex), entityGuids_(std::move(entityGuids)) {}

  std::vector<ValidatedSceneNode> nodes_;
  std::vector<std::optional<std::size_t>> parents_;
  std::optional<std::size_t> activeCameraIndex_;
  std::optional<AssetGuid> environment_;
  bool blackSkyBackground_;
  std::optional<std::size_t> localShadowLightIndex_;
  std::optional<std::size_t> planarReflectionIndex_;
  std::vector<EntityGuid> entityGuids_;
};

}  // namespace atlantis::asset_system

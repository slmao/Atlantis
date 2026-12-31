#pragma once

#include <atlantis/runtime/animation_host.h>
#include <atlantis/runtime/planar_reflection.h>

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/material_types.h>
#include <atlantis/asset_system/texture_types.h>
#include <atlantis/asset_system/validated_scene_data.h>
#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/result.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/types.h>
#include <atlantis/runtime/bootstrap_config.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/runtime/init_error.h>
#include <atlantis/world/scene_instantiation.h>
#include <atlantis/world/world.h>

#include <array>
#include <cstdint>
#include <string>
#include <unordered_map>
#include <vector>

namespace atlantis::runtime {

// Plan 0018 Section P11: materialDataMap/textureDataMap are CPU-only --
// no SampledTexture, Sampler, Pipeline, or Material is ever constructed
// by the scene load (Spec 0018 D8 Phase 1's own hard constraint: no
// RenderTarget exists yet at this point in initializeSteps()).
// materialDataMap is keyed by material AssetId; textureDataMap is keyed by
// texture AssetId (D10's own free deduplication -- two materials naming the
// same texture load it once).
//
// Spec 0051 R7 / ADR-0102 D6 (Plan 0051 P5): the scene is the bake output --
// the Runtime World Runtime's frame reads -- not an authoring world::World.
// Its EntityGuid -> EntityId map (scene.entities) is the EntityRef
// resolver's input (ADR-0097 D6).
// Plan 0062 P5 (ADR-0123 D2): one mesh's CPU geometry for picking -- its
// positions (the vertex layout's location-0 Float3), its triangle list's
// indices widened to 32 bits, and its local axis-aligned bounds. Retained
// only when BootstrapConfig::retainPickGeometry is set.
struct PickMeshGeometry {
  std::vector<std::array<float, 3>> positions;
  std::vector<std::uint32_t> indices;
  atlantis::asset_system::AssetGuid assetGuid{};
  std::array<float, 3> localMin{0.0f, 0.0f, 0.0f};
  std::array<float, 3> localMax{0.0f, 0.0f, 0.0f};
};

// Plan 0062 P3 (ADR-0123 D2, D3): the pick service's ray (world space; the
// direction unit length) and its answer -- the nearest hit entity and the
// distance to it along the ray.
struct PickRay {
  std::array<float, 3> origin{0.0f, 0.0f, 0.0f};
  std::array<float, 3> direction{0.0f, 0.0f, -1.0f};
};

struct PickHit {
  atlantis::asset_system::EntityGuid entity;
  float distance = 0.0f;
  friend bool operator==(const PickHit&, const PickHit&) = default;
};

// An entity's mesh local bounds (RuntimeApplication::renderableLocalBounds()).
struct LocalBounds {
  std::array<float, 3> min{0.0f, 0.0f, 0.0f};
  std::array<float, 3> max{0.0f, 0.0f, 0.0f};
  friend bool operator==(const LocalBounds&, const LocalBounds&) = default;
};

// Spec 0269 / ADR 0306 D3 & Spec 0270 / ADR 0307 D1/D4: CPU scene cache for async scrolling & dynamic transform GI.
using StaticVoxelMeshMap = std::unordered_map<atlantis::asset_system::AssetId, PickMeshGeometry>;

struct StaticVoxelInstance {
  atlantis::world::ecs::EntityId entity{};
  atlantis::asset_system::AssetId meshAsset = 0;
  std::array<float, 16> worldMatrix{};
  std::array<float, 3> worldMin{0.0f, 0.0f, 0.0f};
  std::array<float, 3> worldMax{0.0f, 0.0f, 0.0f};
  std::array<float, 3> linearAlbedo{0.73f, 0.73f, 0.73f};
  std::array<float, 3> linearEmissive{0.0f, 0.0f, 0.0f};
  bool pureMetal = false;
  bool doubleSided = false;
  bool isPureGiCard = false;  // Spec 0363 / ADR 0396 D2: tags voxel bit 2 for Surfel NEE deduplication.
  // Optional non-zero key for synthetic GI emitters (e.g., Spec 0342 pure Emissive Cards) outside ecs::World.
  std::uint64_t syntheticKey = 0;
};

struct StaticVoxelSceneCache {
  std::shared_ptr<const StaticVoxelMeshMap> meshes;
  std::vector<StaticVoxelInstance> instances;
  std::unordered_map<std::uint64_t, std::size_t> entityToIndex;
  atlantis::renderer::WorldProbeGridConfig baseConfig{};
  atlantis::renderer::WorldProbeGridConfig baseFarConfig{};
  bool scrollable = false;
  bool hasFarCascade = false;
  bool farFieldScrollable = false;
  std::uint32_t farFieldDim = 0;
};

struct SceneLoadOutcome {
  atlantis::world::BakedScene scene;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::renderer::Mesh> meshResourceMap;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData> materialDataMap;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData> textureDataMap;
  // Plan 0047 P17: the loaded scene's persistent identity.
  atlantis::asset_system::AssetGuid sceneGuid;
  // Plan 0062 P5: keyed by mesh AssetId; empty unless the configuration
  // asked for it (BootstrapConfig::retainPickGeometry).
  std::unordered_map<atlantis::asset_system::AssetId, PickMeshGeometry> pickGeometry;
  std::optional<atlantis::world::ecs::EntityId> localShadowLight;
  std::optional<PlanarReceiver> planarReceiver;
  // Spec 0265 / ADR 0302 & Spec 0269 / ADR 0306: populated only when BootstrapConfig::diffuseGiMode != Legacy.
  std::optional<atlantis::renderer::SceneSurfaceCacheUpload> diffuseGiSurfaceCache;
  std::optional<StaticVoxelSceneCache> diffuseGiVoxelCache;
  // Spec 0273 A1 R4: non-Renderable root nodes with descendant Renderables for automatic multi-part rig binding.
  std::vector<SceneRigCandidate> rigCandidates;
  // Authored scene node parent links so rigid-body animated children compose with live parent WorldMatrix.
  std::vector<SceneNodeParentLink> parentLinks;
};

[[nodiscard]] std::vector<SceneRigCandidate> collectSceneRigCandidates(
    const atlantis::asset_system::ValidatedSceneData& scene);
[[nodiscard]] std::vector<SceneNodeParentLink> collectSceneParentLinks(
    const atlantis::asset_system::ValidatedSceneData& scene);

// Plan 0015 Section D10, steps (a)-(g) -- factored out of
// RuntimeApplication::initializeSteps() into its own free function so
// V20's own manifest-load, scene-decode, and dependency-unresolved
// failure paths are directly testable without a real Platform session
// or GPU Device: each of those three conditions is detected at steps
// (a)/(b)/(d), strictly before device is ever dereferenced (step (e),
// mesh creation, is the only step that touches it, and only when
// distinctIds is non-empty) -- a test exercising only those three
// conditions, or a scene with no Renderable references at all, may
// safely pass nullptr. RuntimeApplication::initializeSteps() itself
// always passes a real, already-constructed Device. Spec 0051 (ruling
// Q1 B2): catalog -> decode -> dependency load -> bakeScene().
[[nodiscard]] atlantis::Result<SceneLoadOutcome, RuntimeInitError> loadAndBakeScene(
    const BootstrapConfig& config, atlantis::rhi::Device* device,
    const atlantis::rhi::VertexInputLayout& vertexInputLayout,
    const asset_system::AssetCatalog* catalog = nullptr,
    std::optional<asset_system::ValidatedSceneData> decoded = {});
[[nodiscard]] Result<asset_system::ValidatedSceneData, RuntimeInitError> decodeCatalogScene(
    const asset_system::AssetCatalog& catalog, const asset_system::AssetGuid& scene);
[[nodiscard]] std::optional<atlantis::world::ecs::EntityId> resolveLocalShadowLight(
    const asset_system::ValidatedSceneData& scene, const atlantis::world::BakedScene& baked);

// Plan 0065 P4 (ADR-0131 D4): what a running Runtime has loaded, which a
// reload reuses instead of loading again.
struct LoadedSceneResources {
  const std::unordered_map<atlantis::asset_system::AssetId, atlantis::renderer::Mesh>& meshes;
  const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData>& materials;
  const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData>& textures;
};

// A reload's load and bake: `scene`'s mesh and material references resolved
// through the catalog at `assetCatalogPath` and everything `loaded` lacks
// loaded -- meshes uploaded (and their pick geometry built when retained),
// material and texture data read -- with loadAndBakeScene()'s own checks and
// errors; then bakeScene(). Nothing in `loaded` is touched: the caller swaps.
// meshes/materials/textures name everything the new scene references, new or
// reused, so the swap can release the rest.
struct SceneReloadOutcome {
  atlantis::world::BakedScene scene;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::renderer::Mesh> newMeshes;
  std::unordered_map<atlantis::asset_system::AssetId, PickMeshGeometry> newPickGeometry;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData> newMaterials;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData> newTextures;
  std::vector<atlantis::asset_system::AssetId> meshes;
  std::vector<atlantis::asset_system::AssetId> materials;
  std::vector<atlantis::asset_system::AssetId> textures;
  std::optional<atlantis::world::ecs::EntityId> localShadowLight;
  std::optional<PlanarReceiver> planarReceiver;
};

[[nodiscard]] atlantis::Result<SceneReloadOutcome, RuntimeInitError> loadSceneForReload(
    const std::string& assetCatalogPath, const atlantis::asset_system::ValidatedSceneData& scene,
    const LoadedSceneResources& loaded, atlantis::rhi::Device* device,
    const atlantis::rhi::VertexInputLayout& vertexInputLayout, bool retainPickGeometry);

}  // namespace atlantis::runtime

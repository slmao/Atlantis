#pragma once

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/material_types.h>
#include <atlantis/asset_system/static_mesh_asset_data.h>
#include <atlantis/asset_system/texture_types.h>
#include <atlantis/asset_system/validated_scene_data.h>
#include <atlantis/rhi/types.h>
#include <atlantis/runtime/scene_load.h>

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <thread>
#include <unordered_map>
#include <utility>
#include <vector>

namespace atlantis::runtime {

enum class AsyncAssetKind : std::uint32_t {
  Mesh = 0,
  Material = 1,
  Scene = 2,
};

enum class AsyncAssetLoadStatus : std::uint32_t {
  Invalid = 0,
  Pending = 1,
  Loading = 2,
  Ready = 3,
  Failed = 4,
  Cancelled = 5,
  Released = 6,
};

struct DecodedMeshPayload {
  atlantis::asset_system::AssetId assetId = 0;
  atlantis::asset_system::AssetGuid guid{};
  std::optional<atlantis::asset_system::StaticMeshAssetData> mesh;
  std::optional<PickMeshGeometry> pickGeometry;
  std::optional<atlantis::asset_system::SkinAssetData> skin;
  atlantis::asset_system::AnimationClipSet clips;
};

struct DecodedMaterialPayload {
  atlantis::asset_system::AssetId assetId = 0;
  atlantis::asset_system::AssetGuid guid{};
  atlantis::asset_system::MaterialAssetData material{};
  std::vector<std::pair<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData>> textures;
};

struct DecodedScenePayload {
  atlantis::asset_system::AssetGuid sceneGuid{};
  std::optional<atlantis::asset_system::ValidatedSceneData> scene;
  std::vector<DecodedMeshPayload> meshes;
  std::vector<DecodedMaterialPayload> materials;
};

struct CompletedAsyncAssetJob {
  std::uint64_t requestId = 0;
  AsyncAssetKind kind = AsyncAssetKind::Mesh;
  atlantis::asset_system::AssetGuid guid{};
  std::uint64_t sceneGeneration = 0;
  bool cancelOnSceneSwitch = true;
  bool succeeded = false;
  bool cancelled = false;
  std::string errorMessage;
  std::optional<DecodedMeshPayload> meshPayload;
  std::optional<DecodedMaterialPayload> materialPayload;
  std::optional<DecodedScenePayload> scenePayload;
};

// Lazy background CPU asset decoder obeying ADR-0004 (no RHI/World) and ADR-0043 (AssetSystem only) (Spec 0232 R2).
class AsyncAssetLoader {
 public:
  AsyncAssetLoader(std::string assetCatalogPath, std::optional<atlantis::rhi::VertexInputLayout> pickVertexLayout = {});
  ~AsyncAssetLoader();

  AsyncAssetLoader(const AsyncAssetLoader&) = delete;
  AsyncAssetLoader& operator=(const AsyncAssetLoader&) = delete;
  AsyncAssetLoader(AsyncAssetLoader&&) = delete;
  AsyncAssetLoader& operator=(AsyncAssetLoader&&) = delete;

  void enqueue(std::uint64_t requestId, AsyncAssetKind kind, const atlantis::asset_system::AssetGuid& guid,
               std::uint64_t sceneGeneration, bool cancelOnSceneSwitch);
  bool cancelInFlight(std::uint64_t requestId);
  [[nodiscard]] bool isInFlightLoading(std::uint64_t requestId) const;
  [[nodiscard]] std::vector<CompletedAsyncAssetJob> popCompleted(std::uint32_t maxCount);
  void stop();
  [[nodiscard]] bool workerStarted() const noexcept;

 private:
  struct JobControl {
    std::atomic<bool> cancelled{false};
    std::atomic<bool> loading{false};
  };

  struct PendingJob {
    std::uint64_t requestId = 0;
    AsyncAssetKind kind = AsyncAssetKind::Mesh;
    atlantis::asset_system::AssetGuid guid{};
    std::uint64_t sceneGeneration = 0;
    bool cancelOnSceneSwitch = true;
    std::shared_ptr<JobControl> control;
  };

  void workerLoop();
  [[nodiscard]] CompletedAsyncAssetJob executeJob(const PendingJob& job,
                                                  std::shared_ptr<const atlantis::asset_system::AssetCatalog>& catalog);
  [[nodiscard]] bool decodeMesh(const atlantis::asset_system::AssetCatalog& catalog,
                                const atlantis::asset_system::AssetGuid& guid, const JobControl& control,
                                DecodedMeshPayload& out, std::string& outErr) const;
  [[nodiscard]] bool decodeMaterial(const atlantis::asset_system::AssetCatalog& catalog,
                                    const atlantis::asset_system::AssetGuid& guid, const JobControl& control,
                                    DecodedMaterialPayload& out, std::string& outErr) const;
  [[nodiscard]] bool decodeScene(const atlantis::asset_system::AssetCatalog& catalog,
                                 const atlantis::asset_system::AssetGuid& guid, const JobControl& control,
                                 DecodedScenePayload& out, std::string& outErr) const;

  std::string assetCatalogPath_;
  std::optional<atlantis::rhi::VertexInputLayout> pickVertexLayout_;

  mutable std::mutex mutex_;
  std::condition_variable cv_;
  std::deque<PendingJob> pendingQueue_;
  std::deque<CompletedAsyncAssetJob> completedQueue_;
  std::unordered_map<std::uint64_t, std::shared_ptr<JobControl>> inFlight_;
  bool stopRequested_ = false;
  bool workerStarted_ = false;
  std::thread worker_;
};

}  // namespace atlantis::runtime

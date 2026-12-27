#include <atlantis/runtime/async_asset_loader.h>

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/load.h>
#include <atlantis/asset_system/load_material.h>
#include <atlantis/asset_system/load_texture.h>

#include "scene_picking.h"

#include <algorithm>
#include <array>
#include <filesystem>
#include <fstream>
#include <unordered_set>

namespace atlantis::runtime {

namespace {

namespace fs = std::filesystem;
using namespace atlantis::asset_system;

[[nodiscard]] std::optional<std::vector<std::byte>> readBinaryFile(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  if (!in.is_open()) return std::nullopt;
  in.seekg(0, std::ios::end);
  const std::streamoff size = in.tellg();
  if (size <= 0) return std::nullopt;
  in.seekg(0, std::ios::beg);
  std::vector<std::byte> bytes(static_cast<std::size_t>(size));
  if (!in.read(reinterpret_cast<char*>(bytes.data()), size)) return std::nullopt;
  return bytes;
}

}  // namespace

AsyncAssetLoader::AsyncAssetLoader(std::string assetCatalogPath,
                                   std::optional<atlantis::rhi::VertexInputLayout> pickVertexLayout)
    : assetCatalogPath_(std::move(assetCatalogPath)), pickVertexLayout_(std::move(pickVertexLayout)) {}

AsyncAssetLoader::~AsyncAssetLoader() { stop(); }

void AsyncAssetLoader::enqueue(std::uint64_t requestId, AsyncAssetKind kind, const AssetGuid& guid,
                               std::uint64_t sceneGeneration, bool cancelOnSceneSwitch) {
  auto ctrl = std::make_shared<JobControl>();
  {
    std::lock_guard<std::mutex> lock(mutex_);
    if (stopRequested_) return;
    if (!workerStarted_) {
      workerStarted_ = true;
      worker_ = std::thread(&AsyncAssetLoader::workerLoop, this);
    }
    inFlight_.emplace(requestId, ctrl);
    pendingQueue_.push_back(PendingJob{
        .requestId = requestId,
        .kind = kind,
        .guid = guid,
        .sceneGeneration = sceneGeneration,
        .cancelOnSceneSwitch = cancelOnSceneSwitch,
        .control = std::move(ctrl),
    });
  }
  cv_.notify_one();
}

bool AsyncAssetLoader::cancelInFlight(std::uint64_t requestId) {
  std::lock_guard<std::mutex> lock(mutex_);
  const auto it = inFlight_.find(requestId);
  if (it == inFlight_.end()) return false;
  it->second->cancelled.store(true, std::memory_order_release);
  return true;
}

bool AsyncAssetLoader::isInFlightLoading(std::uint64_t requestId) const {
  std::lock_guard<std::mutex> lock(mutex_);
  const auto it = inFlight_.find(requestId);
  return it != inFlight_.end() && it->second->loading.load(std::memory_order_acquire);
}

std::vector<CompletedAsyncAssetJob> AsyncAssetLoader::popCompleted(std::uint32_t maxCount) {
  std::vector<CompletedAsyncAssetJob> out;
  std::lock_guard<std::mutex> lock(mutex_);
  const std::size_t limit = maxCount == 0u ? completedQueue_.size()
                                           : std::min<std::size_t>(completedQueue_.size(), maxCount);
  out.reserve(limit);
  for (std::size_t i = 0; i < limit; ++i) {
    out.push_back(std::move(completedQueue_.front()));
    completedQueue_.pop_front();
  }
  return out;
}

void AsyncAssetLoader::stop() {
  std::thread toJoin;
  {
    std::lock_guard<std::mutex> lock(mutex_);
    stopRequested_ = true;
    for (auto& [id, ctrl] : inFlight_) ctrl->cancelled.store(true, std::memory_order_release);
    pendingQueue_.clear();
    if (worker_.joinable()) toJoin = std::move(worker_);
  }
  cv_.notify_all();
  if (toJoin.joinable()) toJoin.join();
  std::lock_guard<std::mutex> lock(mutex_);
  inFlight_.clear();
  completedQueue_.clear();
}

bool AsyncAssetLoader::workerStarted() const noexcept {
  std::lock_guard<std::mutex> lock(mutex_);
  return workerStarted_;
}

void AsyncAssetLoader::workerLoop() {
  std::shared_ptr<const AssetCatalog> cachedCatalog;
  for (;;) {
    PendingJob job{};
    {
      std::unique_lock<std::mutex> lock(mutex_);
      cv_.wait(lock, [&] { return stopRequested_ || !pendingQueue_.empty(); });
      if (stopRequested_) return;
      job = std::move(pendingQueue_.front());
      pendingQueue_.pop_front();
      job.control->loading.store(true, std::memory_order_release);
    }

    CompletedAsyncAssetJob done = executeJob(job, cachedCatalog);

    {
      std::lock_guard<std::mutex> lock(mutex_);
      inFlight_.erase(job.requestId);
      if (!stopRequested_) completedQueue_.push_back(std::move(done));
    }
  }
}

CompletedAsyncAssetJob AsyncAssetLoader::executeJob(const PendingJob& job,
                                                    std::shared_ptr<const AssetCatalog>& catalog) {
  CompletedAsyncAssetJob out{};
  out.requestId = job.requestId;
  out.kind = job.kind;
  out.guid = job.guid;
  out.sceneGeneration = job.sceneGeneration;
  out.cancelOnSceneSwitch = job.cancelOnSceneSwitch;

  if (job.control->cancelled.load(std::memory_order_acquire)) {
    out.cancelled = true;
    return out;
  }

  if (!catalog) {
    if (assetCatalogPath_.empty()) {
      out.errorMessage = "asset catalog path is empty";
      return out;
    }
    auto loaded = loadAssetCatalog(assetCatalogPath_);
    if (loaded.isErr()) {
      out.errorMessage = "failed to load asset catalog";
      return out;
    }
    catalog = std::make_shared<AssetCatalog>(std::move(loaded.value()));
  }

  if (job.control->cancelled.load(std::memory_order_acquire)) {
    out.cancelled = true;
    return out;
  }

  std::string err;
  switch (job.kind) {
    case AsyncAssetKind::Mesh: {
      DecodedMeshPayload payload{};
      if (decodeMesh(*catalog, job.guid, *job.control, payload, err)) {
        out.succeeded = true;
        out.meshPayload = std::move(payload);
      } else if (job.control->cancelled.load(std::memory_order_acquire)) {
        out.cancelled = true;
      } else {
        out.errorMessage = std::move(err);
      }
      return out;
    }
    case AsyncAssetKind::Material: {
      DecodedMaterialPayload payload{};
      if (decodeMaterial(*catalog, job.guid, *job.control, payload, err)) {
        out.succeeded = true;
        out.materialPayload = std::move(payload);
      } else if (job.control->cancelled.load(std::memory_order_acquire)) {
        out.cancelled = true;
      } else {
        out.errorMessage = std::move(err);
      }
      return out;
    }
    case AsyncAssetKind::Scene: {
      DecodedScenePayload payload{};
      if (decodeScene(*catalog, job.guid, *job.control, payload, err)) {
        out.succeeded = true;
        out.scenePayload = std::move(payload);
      } else if (job.control->cancelled.load(std::memory_order_acquire)) {
        out.cancelled = true;
      } else {
        out.errorMessage = std::move(err);
      }
      return out;
    }
  }
  out.errorMessage = "invalid async asset kind";
  return out;
}

bool AsyncAssetLoader::decodeMesh(const AssetCatalog& catalog, const AssetGuid& guid, const JobControl& control,
                                  DecodedMeshPayload& out, std::string& outErr) const {
  if (control.cancelled.load(std::memory_order_acquire)) return false;
  const AssetCatalogRecord* rec = catalog.find(guid);
  if (rec == nullptr || rec->type != CatalogAssetType::Mesh) {
    outErr = "mesh asset not found in catalog";
    return false;
  }
  auto loaded = loadStaticMeshAsset(rec->artifact, rec->metadata);
  if (loaded.isErr()) {
    outErr = "failed decoding mesh artifact";
    return false;
  }
  if (control.cancelled.load(std::memory_order_acquire)) return false;

  out.assetId = rec->assetId;
  out.guid = rec->guid;
  out.mesh = std::move(loaded.value());

  if (pickVertexLayout_.has_value()) {
    auto pick = out.mesh->indexType() == MeshIndexType::Uint32
                    ? detail::buildPickGeometry(*pickVertexLayout_, out.mesh->vertexBytes(), out.mesh->indices32())
                    : detail::buildPickGeometry(*pickVertexLayout_, out.mesh->vertexBytes(), out.mesh->indices());
    pick.assetGuid = rec->guid;
    out.pickGeometry = std::move(pick);
  }

  // Opportunistically decode companion .askin/.aanim files off the frame thread (Spec 0232 R2).
  std::error_code ec;
  fs::path meshPath(rec->artifact);
  if (meshPath.is_relative()) meshPath = fs::path(assetCatalogPath_).parent_path() / meshPath;
  const fs::path skinPath(meshPath.string() + ".askin");
  if (!control.cancelled.load(std::memory_order_acquire) && fs::is_regular_file(skinPath, ec)) {
    if (const auto bytes = readBinaryFile(skinPath)) {
      auto decodedSkin = decodeSkinArtifact(*bytes);
      if (decodedSkin.isOk() && decodedSkin.value().vertices.size() == out.mesh->vertexCount()) {
        out.skin = std::move(decodedSkin.value());
      }
    }
  }
  const fs::path animPath(meshPath.string() + ".aanim");
  if (!control.cancelled.load(std::memory_order_acquire) && fs::is_regular_file(animPath, ec)) {
    if (const auto bytes = readBinaryFile(animPath)) {
      auto decodedAnim = decodeAnimationArtifact(*bytes);
      if (decodedAnim.isOk()) out.clips = std::move(decodedAnim.value());
    }
  }
  return !control.cancelled.load(std::memory_order_acquire);
}

bool AsyncAssetLoader::decodeMaterial(const AssetCatalog& catalog, const AssetGuid& guid, const JobControl& control,
                                      DecodedMaterialPayload& out, std::string& outErr) const {
  if (control.cancelled.load(std::memory_order_acquire)) return false;
  const AssetCatalogRecord* rec = catalog.find(guid);
  if (rec == nullptr || rec->type != CatalogAssetType::Material) {
    outErr = "material asset not found in catalog";
    return false;
  }
  auto loadedMat = loadMaterialAsset(rec->artifact, rec->metadata, rec);
  if (loadedMat.isErr()) {
    outErr = "failed decoding material artifact";
    return false;
  }
  const MaterialAssetData& mat = loadedMat.value();
  out.assetId = rec->assetId;
  out.guid = rec->guid;
  out.material = mat;

  std::unordered_set<AssetId> seenTex;
  const std::array<std::pair<AssetId, bool>, 13> slots{{
      {mat.textureAsset, false},
      {mat.normalMapTexture, false},
      {mat.emissiveTexture, false},
      {mat.metallicRoughnessMap, true},
      {mat.occlusionMap, true},
      {mat.macroTintMap, false},
      {mat.layerAlbedoHeightAtlas, false},
      {mat.layerNormalAtlas, false},
      {mat.layerArmAtlas, false},
      {mat.splatWeightMap1, false},
      {mat.layerAlbedoHeightArray, false},
      {mat.layerNormalArray, false},
      {mat.layerArmArray, false},
  }};
  for (const auto& [texId, usePreview] : slots) {
    if (control.cancelled.load(std::memory_order_acquire)) return false;
    if (texId == 0 || !seenTex.insert(texId).second) continue;
    const AssetCatalogRecord* texRec = catalog.find(texId);
    if (texRec == nullptr || texRec->type != CatalogAssetType::Texture) {
      outErr = "material references missing texture asset";
      return false;
    }
    if (usePreview) {
      auto texRes = loadPreviewBaseColorTexture(*texRec);
      if (texRes.isErr()) {
        outErr = "failed decoding material preview texture artifact";
        return false;
      }
      out.textures.emplace_back(texId, std::move(texRes.value()));
    } else {
      auto texRes = loadTextureAsset(texRec->artifact, texRec->metadata);
      if (texRes.isErr()) {
        outErr = "failed decoding material texture artifact";
        return false;
      }
      out.textures.emplace_back(texId, std::move(texRes.value()));
    }
  }
  return !control.cancelled.load(std::memory_order_acquire);
}

bool AsyncAssetLoader::decodeScene(const AssetCatalog& catalog, const AssetGuid& guid, const JobControl& control,
                                   DecodedScenePayload& out, std::string& outErr) const {
  if (control.cancelled.load(std::memory_order_acquire)) return false;
  auto decoded = decodeCatalogScene(catalog, guid);
  if (decoded.isErr()) {
    outErr = "failed decoding catalog scene";
    return false;
  }
  const ValidatedSceneData& scene = decoded.value();
  out.sceneGuid = guid;

  std::unordered_set<AssetId> seenMeshes;
  std::unordered_set<AssetId> seenMaterials;
  for (std::size_t i = 0; i < scene.nodeCount(); ++i) {
    if (control.cancelled.load(std::memory_order_acquire)) return false;
    const auto& node = scene.node(i);
    if (!node.renderable.has_value()) continue;
    const AssetId meshId = node.renderable->meshAsset;
    if (seenMeshes.insert(meshId).second) {
      const AssetCatalogRecord* meshRec = catalog.find(meshId);
      if (meshRec == nullptr || meshRec->type != CatalogAssetType::Mesh) {
        outErr = "scene references unresolved mesh";
        return false;
      }
      DecodedMeshPayload mp{};
      if (!decodeMesh(catalog, meshRec->guid, control, mp, outErr)) return false;
      out.meshes.push_back(std::move(mp));
    }
    if (node.renderable->materialAsset.has_value()) {
      const AssetId matId = *node.renderable->materialAsset;
      if (seenMaterials.insert(matId).second) {
        const AssetCatalogRecord* matRec = catalog.find(matId);
        if (matRec == nullptr || matRec->type != CatalogAssetType::Material) {
          outErr = "scene references unresolved material";
          return false;
        }
        DecodedMaterialPayload matp{};
        if (!decodeMaterial(catalog, matRec->guid, control, matp, outErr)) return false;
        out.materials.push_back(std::move(matp));
      }
    }
  }
  if (control.cancelled.load(std::memory_order_acquire)) return false;
  out.scene = std::move(decoded.value());
  return true;
}

}  // namespace atlantis::runtime

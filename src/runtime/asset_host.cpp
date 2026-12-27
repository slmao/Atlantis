#include "asset_host.h"
#include "asset_rebuild_host.h"
#include "material_authoring.h"
#include "prefab_projection.h"
#include "project_assets_scan.h"
#include "scene_recovery_store.h"
#include "static_group_projection.h"

#include <atlantis/assert.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/guid_mint.h>
#include <atlantis/asset_system/load.h>
#include <atlantis/asset_system/load_material.h>
#include <atlantis/asset_system/load_texture.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/texture_artifact.h>
#include <atlantis/log.h>

#include <algorithm>
#include <array>
#include <map>
#include <mutex>
#include <thread>
#include <optional>
#include <utility>

#ifndef _WIN32
#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

namespace atlantis::runtime {
namespace as = asset_system;
namespace ac = connection::assets;
namespace {
ac::ContentMetricRow inspectArtifact(const std::filesystem::path& root, const as::AssetCatalogRecord& record) {
  using E = ac::ContentMetricError;
  const auto refused = [&](E error) -> ac::ContentMetricRow { return {record.guid, error}; };
  const bool mesh = record.type == as::CatalogAssetType::Mesh;
  const bool texture = record.type == as::CatalogAssetType::Texture;
  if (!mesh && !texture) return refused(E::UnsupportedAssetType);
  if (mesh ? (record.artifactSchema != as::kMeshArtifactSchemaVersion &&
              record.artifactSchema != as::kMeshArtifactSchemaVersionU32) :
             record.artifactSchema != as::kTextureArtifactSchemaVersion)
    return refused(E::UnsupportedArtifactSchema);
  auto path = static_groups::pathFromUtf8(record.artifact).make_preferred();
  if (!static_groups::ordinaryPath(root, path)) return refused(E::UnreadableArtifact);
#ifdef _WIN32
  struct File {
    HANDLE handle;
    ~File() { if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle); }
  } file{CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                    FILE_FLAG_OPEN_REPARSE_POINT, nullptr)};
  BY_HANDLE_FILE_INFORMATION before{}, after{};
  if (file.handle == INVALID_HANDLE_VALUE || !GetFileInformationByHandle(file.handle, &before) ||
      (before.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) ||
      before.nNumberOfLinks != 1) return refused(E::UnreadableArtifact);

  // The path checks and final handle name together refuse a redirected parent.
  const DWORD longLength = GetLongPathNameW(path.c_str(), nullptr, 0);
  if (!longLength) return refused(E::UnreadableArtifact);
  std::wstring name(longLength, L'\0');
  const DWORD expanded = GetLongPathNameW(path.c_str(), name.data(), longLength);
  if (!expanded || expanded >= longLength) return refused(E::UnreadableArtifact);
  name.resize(expanded);
  const auto expected = name.starts_with(L"\\\\") ? L"\\\\?\\UNC\\" + name.substr(2) : L"\\\\?\\" + name;
  std::wstring opened(expected.size() + 1, L'\0');
  const DWORD nameLength = GetFinalPathNameByHandleW(file.handle, opened.data(), static_cast<DWORD>(opened.size()),
                                                    FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
  if (nameLength != expected.size() || CompareStringOrdinal(opened.data(), static_cast<int>(nameLength),
      expected.data(), static_cast<int>(expected.size()), TRUE) != CSTR_EQUAL)
    return refused(E::UnreadableArtifact);

  std::array<std::byte, std::max(as::kMeshArtifactHeaderSizeBytes, as::kTextureArtifactHeaderSizeBytes)> bytes{};
  DWORD read = 0;
  if (!ReadFile(file.handle, bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr) ||
      !GetFileInformationByHandle(file.handle, &after) || !static_groups::ordinaryPath(root, path) ||
      before.nFileSizeHigh != after.nFileSizeHigh || before.nFileSizeLow != after.nFileSizeLow ||
      CompareFileTime(&before.ftLastWriteTime, &after.ftLastWriteTime) != 0)
    return refused(E::UnreadableArtifact);
  const auto length = (std::uint64_t{before.nFileSizeHigh} << 32) | before.nFileSizeLow;
  const auto prefix = std::span<const std::byte>{bytes}.first(read);
#else
  struct Fd {
    int fd = -1;
    ~Fd() { if (fd >= 0) ::close(fd); }
  } file{::open(path.c_str(), O_RDONLY | O_NOFOLLOW | O_CLOEXEC)};
  struct stat before{}, after{};
  if (file.fd < 0 || ::fstat(file.fd, &before) != 0 || !S_ISREG(before.st_mode) || before.st_nlink != 1 ||
      before.st_size < 0)
    return refused(E::UnreadableArtifact);
  std::array<std::byte, std::max(as::kMeshArtifactHeaderSizeBytes, as::kTextureArtifactHeaderSizeBytes)> bytes{};
  const ssize_t read = ::pread(file.fd, bytes.data(), bytes.size(), 0);
  if (read < 0 || ::fstat(file.fd, &after) != 0 || !static_groups::ordinaryPath(root, path) ||
      before.st_dev != after.st_dev || before.st_ino != after.st_ino || before.st_size != after.st_size ||
      before.st_mtim.tv_sec != after.st_mtim.tv_sec || before.st_mtim.tv_nsec != after.st_mtim.tv_nsec)
    return refused(E::UnreadableArtifact);
  const auto length = static_cast<std::uint64_t>(before.st_size);
  const auto prefix = std::span<const std::byte>{bytes}.first(static_cast<std::size_t>(read));
#endif
  if (mesh) {
    const auto header = as::inspectMeshContentHeader(prefix, length);
    if (header.isErr()) return refused(E::InvalidArtifact);
    if (header.value().schemaVersion != record.artifactSchema || header.value().assetId != record.assetId)
      return refused(E::InvalidArtifact);
    return {record.guid, ac::MeshContentMetrics{header.value().schemaVersion, header.value().indexCount / 3}};
  }
  const auto header = as::inspectTextureContentHeader(prefix, length);
  if (header.isErr() || header.value().summary.schemaVersion != record.artifactSchema)
    return refused(E::InvalidArtifact);
  const auto& h = header.value();
  return {record.guid, ac::TextureContentMetrics{h.summary.schemaVersion, h.summary.width, h.summary.height,
      h.layout == as::TextureDataLayout::Bc7 ? ac::ContentTextureLayout::Bc7 : ac::ContentTextureLayout::Rgba8,
      h.mipCount, h.pixelPayloadBytes}};
}
}

struct AssetHost::State final : connection::AssetConnection {
  State(std::string path, AssetRebuildHost* rebuild, PreviewProvider preview)
      : path_(std::move(path)), rebuild_(rebuild), preview_(std::move(preview)) {}
  std::string path_;
  AssetRebuildHost* rebuild_;
  PreviewProvider preview_;
  bool previewAdmitted_ = false;
  mutable std::shared_ptr<const as::AssetCatalog> catalog_;
  mutable bool initialized_ = false;
  mutable std::vector<ac::AssetDetails> details_;
  mutable std::vector<ac::AssetSummary> summaries_;
  mutable std::map<as::AssetGuid, FrozenPrefab> prefabs_;
  mutable bool ready_ = false;

  std::filesystem::path projectCheckout_;
  std::atomic<bool> stopProjectRead_{false};
  std::thread projectWorker_;
  mutable std::mutex projectMutex_;
  std::optional<ac::ProjectScan> pendingProject_;
  std::optional<ac::ProjectScan> lastProject_;

  ~State() override {
    stopProjectRead_ = true;
    if (projectWorker_.joinable()) projectWorker_.join();
  }

  ac::ProjectScanResult scanProject() override {
    using R = ac::ProjectScanResult;
    using E = ac::ProjectScanError;
    if (projectCheckout_.empty()) return R::Err(E::Unsupported);
    initialize();
    const ac::ProjectScan pending{as::mintAssetGuids(1).front(), true, false, {}};
    const auto checkout = [root = projectCheckout_, entries = projectPrefabs()](
        std::size_t limit, const std::atomic<bool>& stop) {
      return project_assets::checkout(root, entries, limit, stop);
    };
    if (rebuild_ && rebuild_->hasProjectSources()) return rebuild_->scanProject(pending, catalog_, checkout);
    std::lock_guard lock(projectMutex_);
    if (pendingProject_) return R::Err(E::Busy);
    if (projectWorker_.joinable()) projectWorker_.join();
    pendingProject_ = pending;
    try {
      projectWorker_ = std::thread([this, scan = pending, checkout, ready = ready_]() mutable {
        scan.pending = false;
        scan.catalogReady = ready;
        ac::ProjectRoot prefabs{ac::ProjectRootKind::Prefabs, ac::ProjectCoverage::Unavailable,
                                "The checkout source scan failed.", {}};
        try {
          prefabs = checkout(ac::kProjectEntries, stopProjectRead_);
        } catch (const std::exception&) {
          // Leave the checkout explicitly unavailable.
        }
        scan.roots = {{ac::ProjectRootKind::Inbox, ac::ProjectCoverage::Unavailable,
                       "This Runtime has no trusted managed profile.", {}}, std::move(prefabs)};
        project_assets::verifyLimits(scan);
        std::lock_guard settled(projectMutex_);
        lastProject_ = std::move(scan);
        pendingProject_.reset();
      });
    } catch (const std::system_error&) {
      pendingProject_.reset();
      return R::Err(E::Unavailable);
    }
    return R::Ok(pending);
  }
  ac::ProjectScanResult projectScanStatus(const as::AssetGuid& id) const override {
    using R = ac::ProjectScanResult;
    using E = ac::ProjectScanError;
    if (projectCheckout_.empty()) return R::Err(E::Unsupported);
    if (rebuild_ && rebuild_->hasProjectSources()) return rebuild_->projectScanStatus(id);
    std::lock_guard lock(projectMutex_);
    if (pendingProject_ && pendingProject_->id == id) return R::Ok(*pendingProject_);
    if (lastProject_ && lastProject_->id == id) return R::Ok(*lastProject_);
    return R::Err(E::UnknownScan);
  }
  project_assets::FrozenPrefabs projectPrefabs() const {
    project_assets::FrozenPrefabs out;
    if (!catalog_) return out;
    for (const auto& [guid, prefab] : prefabs_) {
      const auto* record = catalog_->find(guid);
      if (record && record->source.root == as::CatalogRoot::Assets && record->source.subKey.empty())
        out.emplace(record->source.path, project_assets::PrefabEvidence{guid, prefab.revision});
    }
    return out;
  }

  void initialize() const {
    if (initialized_) return;
    initialized_ = true;
    auto loaded = as::loadAssetCatalog(path_);
    if (loaded.isErr()) {
      ATLANTIS_LOG_ERROR("assets: catalog unavailable ({})", as::toString(loaded.error()));
      return;
    }
    std::error_code pathError;
    const auto catalogPath = std::filesystem::absolute(static_groups::pathFromUtf8(path_), pathError);
    for (const auto& r : loaded.value().records()) {
      ac::AssetType type = ac::AssetType::Mesh;
      switch (r.type) {
        case as::CatalogAssetType::Mesh: type = ac::AssetType::Mesh; break;
        case as::CatalogAssetType::Texture: type = ac::AssetType::Texture; break;
        case as::CatalogAssetType::Material: type = ac::AssetType::Material; break;
        case as::CatalogAssetType::Scene: type = ac::AssetType::Scene; break;
        case as::CatalogAssetType::Environment: type = ac::AssetType::Environment; break;
        case as::CatalogAssetType::Vfx: continue;  // Spec 0285 / ADR 0322 D1: atlantis.remote/1 unchanged.
        case as::CatalogAssetType::GltfImport: ATLANTIS_CHECK(false); break;
      }
      const bool isPrefab = prefabs::nameOf(r).has_value();
      if (isPrefab && !pathError) {
        // Names live only in the source. Freeze the verified projection when
        // the catalog settles so queries and authoring admission share it.
        std::string bytes;
        auto projection = prefabs::project(catalogPath.lexically_normal().parent_path(), loaded.value(), r.guid, &bytes);
        if (projection.isOk()) {
          const auto digest = digestSceneBytes(bytes);
          if (digest) prefabs_.emplace(r.guid, FrozenPrefab{std::move(projection.value()), std::move(bytes), *digest});
        }
      }
      details_.push_back({r.guid, type, as::toString(r.source), r.artifactSchema, r.sourceSchema, r.tool, r.dependencies,
                          rebuild_ ? rebuild_->displayName(r.guid) : std::nullopt,
                          rebuild_ ? rebuild_->logicalPath(r.guid) : std::nullopt,
                          isPrefab});
    }
    std::sort(details_.begin(), details_.end(), [](const auto& a, const auto& b) { return a.guid < b.guid; });
    for (const auto& d : details_) summaries_.push_back({d.guid, d.type, d.source, d.displayName, d.logicalPath, d.isPrefab});
    catalog_ = std::make_shared<const as::AssetCatalog>(std::move(loaded.value()));
    ready_ = true;
  }
  Result<std::vector<ac::AssetSummary>, ac::AssetError> listAssets() const override {
    initialize();
    using R = Result<std::vector<ac::AssetSummary>, ac::AssetError>;
    return ready_ ? R::Ok(summaries_) : R::Err(ac::AssetError::CatalogUnavailable);
  }
  Result<ac::AssetDetails, ac::AssetError> getAsset(const as::AssetGuid& guid) const override {
    ATLANTIS_CHECK(guid != as::AssetGuid{});
    initialize();
    using R = Result<ac::AssetDetails, ac::AssetError>;
    if (!ready_) return R::Err(ac::AssetError::CatalogUnavailable);
    const auto it = std::lower_bound(details_.begin(), details_.end(), guid,
                                    [](const auto& d, const auto& key) { return d.guid < key; });
    return it != details_.end() && it->guid == guid ? R::Ok(*it) : R::Err(ac::AssetError::UnknownAsset);
  }
  ac::ContentMetricsResult contentMetrics(std::span<const as::AssetGuid> guids) const override {
    using R = ac::ContentMetricsResult;
    using E = ac::ContentMetricsError;
    if (!ac::validContentMetricsRequest(guids)) return R::Err(E::InvalidRequest);
    initialize();
    if (!catalog_) return R::Err(E::CatalogUnavailable);
    std::error_code ec;
    const auto catalogPath = std::filesystem::absolute(static_groups::pathFromUtf8(path_), ec);
    if (ec) return R::Err(E::CatalogUnavailable);
    const auto root = catalogPath.lexically_normal().parent_path();
    std::vector<ac::ContentMetricRow> rows;
    rows.reserve(guids.size());
    for (const auto& guid : guids) {
      if (const auto* record = catalog_->find(guid)) rows.push_back(inspectArtifact(root, *record));
      else rows.push_back({guid, ac::ContentMetricError::UnknownAsset});
    }
    return R::Ok(std::move(rows));
  }
  ac::StaticGroupResult staticGroup(const as::AssetGuid& guid) const override {
    initialize();
    if (!catalog_) return ac::StaticGroupResult::Err(ac::StaticGroupError::CatalogUnavailable);
    if (rebuild_)
      if (auto group = rebuild_->frozenStaticGroup(guid)) return ac::StaticGroupResult::Ok(std::move(*group));
    std::error_code ec;
    const auto path = std::filesystem::absolute(static_groups::pathFromUtf8(path_), ec);
    if (ec) return ac::StaticGroupResult::Err(ac::StaticGroupError::CatalogUnavailable);
    return static_groups::project(path.lexically_normal().parent_path(), *catalog_, guid);
  }
  ac::StaticGroupResult prefab(const as::AssetGuid& guid) const override {
    using R = ac::StaticGroupResult;
    using E = ac::StaticGroupError;
    initialize();
    if (!catalog_) return R::Err(E::CatalogUnavailable);
    if (const auto found = prefabs_.find(guid); found != prefabs_.end()) return R::Ok(found->second.group);
    const auto* record = catalog_->find(guid);
    if (!record) return R::Err(E::UnknownAsset);
    return R::Err(prefabs::nameOf(*record) ? E::InvalidGroup : E::UnsupportedGroup);
  }
  ac::PrefabRevisionResult prefabRevision(const as::AssetGuid& guid) const override {
    initialize();
    if (const auto found = prefabs_.find(guid); found != prefabs_.end())
      return ac::PrefabRevisionResult::Ok({guid, found->second.revision});
    return ac::PrefabRevisionResult::Err(prefab(guid).error());
  }
  ac::MeshPreviewResult previewMesh(const as::AssetGuid& guid) override {
    using E = ac::PreviewError;
    using R = ac::MeshPreviewResult;
    ATLANTIS_CHECK(guid != as::AssetGuid{});
    if (!preview_.render) return R::Err(E::Unsupported);
    if (!preview_.available || !preview_.available()) return R::Err(E::Unavailable);
    if (std::exchange(previewAdmitted_, true)) return R::Err(E::Busy);
    initialize();
    if (!catalog_) return R::Err(E::CatalogUnavailable);
    const auto* record = catalog_->find(guid);
    if (!record) return R::Err(E::UnknownAsset);
    if (record->type != as::CatalogAssetType::Mesh) return R::Err(E::NotMesh);
    auto mesh = as::loadStaticMeshPreviewAsset(*record);
    if (mesh.isErr()) {
      return R::Err(mesh.error() == as::MeshPreviewLoadError::TooLarge ? E::TooLarge : E::InvalidMesh);
    }
    return preview_.render(guid, std::move(mesh.value()));
  }
  ac::MeshMaterialPreviewResult previewMeshMaterial(const as::AssetGuid& meshGuid,
                                                     const as::AssetGuid& materialGuid) override {
    using E = ac::MeshMaterialPreviewError;
    using R = ac::MeshMaterialPreviewResult;
    ATLANTIS_CHECK(meshGuid != as::AssetGuid{} && materialGuid != as::AssetGuid{});
    if (!preview_.renderPair) return R::Err(E::Unsupported);
    if (!preview_.available || !preview_.available()) return R::Err(E::Unavailable);
    if (std::exchange(previewAdmitted_, true)) return R::Err(E::Busy);
    initialize();
    if (!catalog_) return R::Err(E::CatalogUnavailable);

    const auto* meshRecord = catalog_->find(meshGuid);
    if (!meshRecord) return R::Err(E::UnknownMesh);
    if (meshRecord->type != as::CatalogAssetType::Mesh) return R::Err(E::NotMesh);
    const auto* materialRecord = catalog_->find(materialGuid);
    if (!materialRecord) return R::Err(E::UnknownMaterial);
    if (materialRecord->type != as::CatalogAssetType::Material) return R::Err(E::NotMaterial);
    auto material = as::loadPreviewMaterialAsset(*materialRecord);
    if (material.isErr()) {
      return R::Err(material.error() == as::PreviewArtifactLoadError::TooLarge ? E::TooLarge : E::InvalidMaterial);
    }
    const auto& mat = material.value();
    if (mat.kind != as::MaterialKind::PbrDirectLit || mat.alphaMode != as::MaterialAlphaMode::Opaque)
      return R::Err(E::UnsupportedMaterial);
    const auto values = material_authoring::cookedValues(*catalog_, *materialRecord, mat);
    if (!values) return R::Err(E::DependencyUnavailable);
    auto mesh = as::loadStaticMeshPreviewAsset(*meshRecord);
    if (mesh.isErr()) {
      return R::Err(mesh.error() == as::MeshPreviewLoadError::TooLarge ? E::TooLarge : E::InvalidMesh);
    }
    auto textures = material_authoring::textures(*catalog_, *values);
    if (textures.isErr()) {
      using M = ac::MaterialError;
      if (textures.error() == M::TooLarge) return R::Err(E::TooLarge);
      if (textures.error() == M::UnsupportedMaterial) return R::Err(E::UnsupportedMaterial);
      return R::Err(E::DependencyUnavailable);
    }
    const auto& maps = textures.value();
    return preview_.renderPair(meshGuid, materialGuid, mesh.value(), mat, maps.base,
                               maps.normal ? &*maps.normal : nullptr, maps.emissive ? &*maps.emissive : nullptr,
                               maps.packed ? &*maps.packed : nullptr,
                               maps.occlusion ? &*maps.occlusion : nullptr, maps.occlusion.has_value());
  }
  ac::RenameTextureResult renameTexture(const ac::RenameTextureRequest& request) override {
    if (!rebuild_) return ac::RenameTextureResult::Err(ac::RenameTextureError::Unavailable);
    initialize();
    return rebuild_->renameTexture(request, catalog_);
  }
  ac::MoveTextureResult moveTexture(const ac::MoveTextureRequest& request) override {
    if (!rebuild_) return ac::MoveTextureResult::Err(ac::MoveTextureError::Unavailable);
    initialize();
    return rebuild_->moveTexture(request, catalog_);
  }
  ac::TextureRemovalCheckResult checkTextureRemoval(const ac::TextureRemovalTarget& target) override {
    if (!rebuild_) return ac::TextureRemovalCheckResult::Err(ac::TextureRemovalError::Unavailable);
    initialize();
    return rebuild_->checkTextureRemoval(target, catalog_);
  }
  ac::TextureRemovalCheckResult textureRemovalCheckStatus(ac::TextureRemovalCheckId id) const override {
    return rebuild_ ? rebuild_->textureRemovalCheckStatus(id)
                    : ac::TextureRemovalCheckResult::Err(ac::TextureRemovalError::Unavailable);
  }
  ac::RemoveTextureResult removeTexture(const ac::TextureRemovalTarget& target, ac::TextureRemovalCheckId id) override {
    return rebuild_ ? rebuild_->removeTexture(target, id)
                    : ac::RemoveTextureResult::Err(ac::TextureRemovalError::Unavailable);
  }
  ac::RebuildStartResult rebuild(const as::AssetGuid& guid) override {
    if (!rebuild_) return ac::RebuildStartResult::Err(ac::RebuildError::Unavailable);
    if (auto error = rebuild_->admissionError()) return ac::RebuildStartResult::Err(*error);
    initialize();
    return rebuild_->start(guid, catalog_);
  }
  ac::RebuildStatusResult rebuildStatus(std::optional<ac::RebuildId> id) const override {
    return rebuild_ ? rebuild_->status(id) : ac::RebuildStatusResult::Err(ac::RebuildError::Unavailable);
  }
  ac::StaticGroupReviewResult staticGroupReimportReview(const ac::StaticGroupReviewRequest& request) override {
    if (!rebuild_) return ac::StaticGroupReviewResult::Err(ac::RebuildError::Unavailable);
    if (request.mode == ac::StaticGroupReviewMode::Begin) initialize();
    return rebuild_->reviewStaticGroup(request, catalog_);
  }
  ac::RebuildStartResult commitStaticGroupReimport(const as::AssetGuid& id) override {
    return rebuild_ ? rebuild_->commitStaticGroup(id) : ac::RebuildStartResult::Err(ac::RebuildError::Unavailable);
  }
  ac::ImportStartResult importAsset(std::string_view name, ac::ImportMode mode) override {
    if (!rebuild_) return ac::ImportStartResult::Err(ac::ImportError::Unavailable);
    initialize();
    return rebuild_->startImport(name, mode, catalog_);
  }
  ac::ImportStatusResult importStatus(std::optional<ac::ImportId> id) const override {
    return rebuild_ ? rebuild_->importStatus(id) : ac::ImportStatusResult::Err(ac::ImportError::Unavailable);
  }
  ac::TextureImportStartResult textureImport(std::string_view name, ac::ImportMode mode) override {
    if (!rebuild_) return ac::TextureImportStartResult::Err(ac::ImportError::Unavailable);
    initialize();
    return rebuild_->startTextureImport(name, mode, catalog_);
  }
  ac::TextureImportStatusResult textureImportStatus(std::optional<ac::TextureImportId> id) const override {
    return rebuild_ ? rebuild_->textureImportStatus(id) : ac::TextureImportStatusResult::Err(ac::ImportError::Unavailable);
  }
  ac::TextureImportStartResult normalMapImport(std::string_view name, ac::ImportMode mode) override {
    if (!rebuild_) return ac::TextureImportStartResult::Err(ac::ImportError::Unavailable);
    initialize();
    return rebuild_->startTextureImport(name, mode, catalog_, AssetRebuildHost::TextureKind::Normal);
  }
  ac::TextureImportStatusResult normalMapImportStatus(std::optional<ac::TextureImportId> id) const override {
    return rebuild_ ? rebuild_->textureImportStatus(id, AssetRebuildHost::TextureKind::Normal)
                    : ac::TextureImportStatusResult::Err(ac::ImportError::Unavailable);
  }
  ac::TextureImportStartResult metallicRoughnessImport(std::string_view name, ac::ImportMode mode) override {
    if (!rebuild_) return ac::TextureImportStartResult::Err(ac::ImportError::Unavailable);
    initialize();
    return rebuild_->startTextureImport(name, mode, catalog_, AssetRebuildHost::TextureKind::MetallicRoughness);
  }
  ac::TextureImportStartResult occlusionImport(std::string_view name, ac::ImportMode mode) override {
    if (!rebuild_) return ac::TextureImportStartResult::Err(ac::ImportError::Unavailable);
    initialize();
    return rebuild_->startTextureImport(name, mode, catalog_, AssetRebuildHost::TextureKind::Occlusion);
  }
  ac::TextureImportStatusResult metallicRoughnessImportStatus(std::optional<ac::TextureImportId> id) const override {
    return rebuild_ ? rebuild_->textureImportStatus(id, AssetRebuildHost::TextureKind::MetallicRoughness)
                    : ac::TextureImportStatusResult::Err(ac::ImportError::Unavailable);
  }
  ac::TextureImportStatusResult occlusionImportStatus(std::optional<ac::TextureImportId> id) const override {
    return rebuild_ ? rebuild_->textureImportStatus(id, AssetRebuildHost::TextureKind::Occlusion)
                    : ac::TextureImportStatusResult::Err(ac::ImportError::Unavailable);
  }
  ac::MaterialReadResult materialRead(const as::AssetGuid& guid) const override {
    return readMaterial(guid, ac::MaterialRecipeVersion::Basic);
  }
  ac::MaterialReadResult materialReadWithMaps(const as::AssetGuid& guid) const override {
    return readMaterial(guid, ac::MaterialRecipeVersion::WithMaps);
  }
  ac::MaterialReadResult materialReadWithMetallicRoughness(const as::AssetGuid& guid) const override {
    return readMaterial(guid, ac::MaterialRecipeVersion::WithMetallicRoughness);
  }
  ac::MaterialReadResult materialReadWithOcclusion(const as::AssetGuid& guid) const override {
    return readMaterial(guid, ac::MaterialRecipeVersion::WithOcclusion);
  }
  ac::MaterialReadResult materialReadWithCombinedMaps(const as::AssetGuid& guid) const override {
    return readMaterial(guid, ac::MaterialRecipeVersion::WithCombinedMaps);
  }
  ac::MaterialReadResult readMaterial(const as::AssetGuid& guid, ac::MaterialRecipeVersion version) const {
    using R = ac::MaterialReadResult;
    initialize();
    if (!catalog_) return R::Err(ac::MaterialError::CatalogUnavailable);
    auto recipe = material_authoring::read(*catalog_, guid, version);
    if (recipe.isErr()) return R::Err(recipe.error());
    return R::Ok({guid, recipe.value(), rebuild_ && rebuild_->ownsMaterial(guid),
                  rebuild_ ? rebuild_->activeGeneration() : std::nullopt});
  }
  ac::MaterialSaveResult materialSave(const ac::MaterialSave& request) override {
    if (!rebuild_) return ac::MaterialSaveResult::Err(ac::MaterialError::Unavailable);
    initialize();
    return rebuild_->saveMaterial(request, catalog_);
  }
  ac::MaterialSaveResult materialSaveWithMaps(const ac::MaterialSave& request) override {
    if (!rebuild_) return ac::MaterialSaveResult::Err(ac::MaterialError::Unavailable);
    initialize();
    return rebuild_->saveMaterial(request, catalog_, ac::MaterialRecipeVersion::WithMaps);
  }
  ac::MaterialSaveResult materialSaveWithMetallicRoughness(const ac::MaterialSave& request) override {
    if (!rebuild_) return ac::MaterialSaveResult::Err(ac::MaterialError::Unavailable);
    initialize();
    return rebuild_->saveMaterial(request, catalog_, ac::MaterialRecipeVersion::WithMetallicRoughness);
  }
  ac::MaterialSaveResult materialSaveWithOcclusion(const ac::MaterialSave& request) override {
    if (!rebuild_) return ac::MaterialSaveResult::Err(ac::MaterialError::Unavailable);
    initialize();
    return rebuild_->saveMaterial(request, catalog_, ac::MaterialRecipeVersion::WithOcclusion);
  }
  ac::MaterialSaveResult materialSaveWithCombinedMaps(const ac::MaterialSave& request) override {
    if (!rebuild_) return ac::MaterialSaveResult::Err(ac::MaterialError::Unavailable);
    initialize();
    return rebuild_->saveMaterial(request, catalog_, ac::MaterialRecipeVersion::WithCombinedMaps);
  }
  ac::MaterialStatusResult materialStatus(std::optional<ac::MaterialJobId> id) const override {
    return rebuild_ ? rebuild_->materialStatus(id) : ac::MaterialStatusResult::Err(ac::MaterialError::Unavailable);
  }
  ac::MaterialDraftPreviewResult previewMaterialDraft(const as::AssetGuid& guid,
                                                     const ac::MaterialRecipe& recipe) override {
    if (!ac::basicMaterialValues(recipe.values))
      return ac::MaterialDraftPreviewResult::Err(ac::MaterialError::InvalidRecipe);
    if (!preview_.renderPair) return ac::MaterialDraftPreviewResult::Err(ac::MaterialError::Unsupported);
    return previewMaterialDraftWithMetallicRoughness(guid, recipe);
  }
  ac::MaterialDraftPreviewResult previewMaterialDraftWithMaps(const as::AssetGuid& guid,
      const ac::MaterialRecipe& recipe) override {
    if (recipe.values.metallicRoughnessMap || recipe.values.occlusionMap)
      return ac::MaterialDraftPreviewResult::Err(ac::MaterialError::InvalidRecipe);
    return previewMaterialDraftWithMetallicRoughness(guid, recipe);
  }
  ac::MaterialDraftPreviewResult previewMaterialDraftWithMetallicRoughness(const as::AssetGuid& guid,
      const ac::MaterialRecipe& recipe) override {
    if (recipe.values.occlusionMap)
      return ac::MaterialDraftPreviewResult::Err(ac::MaterialError::InvalidRecipe);
    return previewDraft(guid, recipe, false);
  }
  ac::MaterialDraftPreviewResult previewMaterialDraftWithOcclusion(const as::AssetGuid& guid,
      const ac::MaterialRecipe& recipe) override {
    if (!ac::representsMaterialValues(recipe.values, ac::MaterialRecipeVersion::WithOcclusion))
      return ac::MaterialDraftPreviewResult::Err(ac::MaterialError::InvalidRecipe);
    return previewDraft(guid, recipe, !recipe.values.normalMap && !recipe.values.metallicRoughnessMap);
  }
  ac::MaterialDraftPreviewResult previewMaterialDraftWithCombinedMaps(const as::AssetGuid& guid,
      const ac::MaterialRecipe& recipe) override {
    return previewDraft(guid, recipe, recipe.values.occlusionMap.has_value() ||
        (!recipe.values.normalMap && !recipe.values.metallicRoughnessMap));
  }
  ac::MaterialDraftPreviewResult previewDraft(const as::AssetGuid& guid, const ac::MaterialRecipe& recipe,
                                               bool studioIbl) {
    using E = ac::MaterialError;
    using R = ac::MaterialDraftPreviewResult;
    if (guid == as::AssetGuid{} || !ac::validMaterialRecipe(recipe)) return R::Err(E::InvalidRecipe);
    if (!preview_.renderPair) return R::Err(E::Unavailable);
    if (!preview_.available || !preview_.available()) return R::Err(E::Unavailable);
    if (std::exchange(previewAdmitted_, true)) return R::Err(E::Busy);
    initialize();
    if (!catalog_) return R::Err(E::CatalogUnavailable);
    const auto* record = catalog_->find(guid);
    if (!record) return R::Err(E::UnknownMesh);
    if (record->type != as::CatalogAssetType::Mesh) return R::Err(E::NotMesh);
    auto mesh = as::loadStaticMeshPreviewAsset(*record);
    if (mesh.isErr())
      return R::Err(mesh.error() == as::MeshPreviewLoadError::TooLarge ? E::TooLarge : E::InvalidMesh);
    auto textures = material_authoring::textures(*catalog_, recipe.values);
    if (textures.isErr()) return R::Err(textures.error());
    const auto& maps = textures.value();
    // The pair renderer uses the ID for request-local resource labels only.
    // A draft has no persistent material identity.
    auto image = preview_.renderPair(guid, {}, mesh.value(), material_authoring::previewData(recipe), maps.base,
                                     maps.normal ? &*maps.normal : nullptr,
                                     maps.emissive ? &*maps.emissive : nullptr,
                                     maps.packed ? &*maps.packed : nullptr,
                                     maps.occlusion ? &*maps.occlusion : nullptr, studioIbl);
    if (image.isOk()) return R::Ok({guid, recipe, std::move(image.value().png)});
    using Pair = ac::MeshMaterialPreviewError;
    if (image.error() == Pair::Unavailable) return R::Err(E::Unavailable);
    if (image.error() == Pair::IncompatiblePair) return R::Err(E::IncompatiblePair);
    return R::Err(E::RenderFailed);
  }
};
namespace {
class BorrowedAssets final : public connection::AssetConnection {
 public:
  explicit BorrowedAssets(connection::AssetConnection& host) : host_(host) {}
  Result<std::vector<ac::AssetSummary>, ac::AssetError> listAssets() const override { return host_.listAssets(); }
  Result<ac::AssetDetails, ac::AssetError> getAsset(const as::AssetGuid& guid) const override { return host_.getAsset(guid); }
  ac::ContentMetricsResult contentMetrics(std::span<const as::AssetGuid> guids) const override {
    return host_.contentMetrics(guids);
  }
  ac::StaticGroupResult staticGroup(const as::AssetGuid& guid) const override { return host_.staticGroup(guid); }
  ac::StaticGroupResult prefab(const as::AssetGuid& guid) const override { return host_.prefab(guid); }
  ac::PrefabRevisionResult prefabRevision(const as::AssetGuid& guid) const override { return host_.prefabRevision(guid); }
  ac::ProjectScanResult scanProject() override { return host_.scanProject(); }
  ac::ProjectScanResult projectScanStatus(const as::AssetGuid& id) const override { return host_.projectScanStatus(id); }
  ac::MeshPreviewResult previewMesh(const as::AssetGuid& guid) override { return host_.previewMesh(guid); }
  ac::MeshMaterialPreviewResult previewMeshMaterial(const as::AssetGuid& meshGuid,
                                                    const as::AssetGuid& materialGuid) override {
    return host_.previewMeshMaterial(meshGuid, materialGuid);
  }
  ac::RebuildStartResult rebuild(const as::AssetGuid& guid) override { return host_.rebuild(guid); }
  ac::StaticGroupReviewResult staticGroupReimportReview(const ac::StaticGroupReviewRequest& request) override {
    return host_.staticGroupReimportReview(request);
  }
  ac::RebuildStartResult commitStaticGroupReimport(const as::AssetGuid& id) override {
    return host_.commitStaticGroupReimport(id);
  }
  ac::RenameTextureResult renameTexture(const ac::RenameTextureRequest& request) override {
    return host_.renameTexture(request);
  }
  ac::MoveTextureResult moveTexture(const ac::MoveTextureRequest& request) override {
    return host_.moveTexture(request);
  }
  ac::TextureRemovalCheckResult checkTextureRemoval(const ac::TextureRemovalTarget& target) override {
    return host_.checkTextureRemoval(target);
  }
  ac::TextureRemovalCheckResult textureRemovalCheckStatus(ac::TextureRemovalCheckId id) const override {
    return host_.textureRemovalCheckStatus(id);
  }
  ac::RemoveTextureResult removeTexture(const ac::TextureRemovalTarget& target, ac::TextureRemovalCheckId id) override {
    return host_.removeTexture(target, id);
  }
  ac::RebuildStatusResult rebuildStatus(std::optional<ac::RebuildId> id) const override { return host_.rebuildStatus(id); }
  ac::ImportStartResult importAsset(std::string_view name, ac::ImportMode mode) override {
    return host_.importAsset(name, mode);
  }
  ac::ImportStatusResult importStatus(std::optional<ac::ImportId> id) const override {
    return host_.importStatus(id);
  }
  ac::TextureImportStartResult textureImport(std::string_view name, ac::ImportMode mode) override {
    return host_.textureImport(name, mode);
  }
  ac::TextureImportStatusResult textureImportStatus(std::optional<ac::TextureImportId> id) const override {
    return host_.textureImportStatus(id);
  }
  ac::TextureImportStartResult normalMapImport(std::string_view name, ac::ImportMode mode) override {
    return host_.normalMapImport(name, mode);
  }
  ac::TextureImportStatusResult normalMapImportStatus(std::optional<ac::TextureImportId> id) const override {
    return host_.normalMapImportStatus(id);
  }
  ac::MaterialReadResult materialRead(const as::AssetGuid& guid) const override { return host_.materialRead(guid); }
  ac::MaterialSaveResult materialSave(const ac::MaterialSave& request) override { return host_.materialSave(request); }
  ac::MaterialStatusResult materialStatus(std::optional<ac::MaterialJobId> id) const override {
    return host_.materialStatus(id);
  }
  ac::MaterialDraftPreviewResult previewMaterialDraft(const as::AssetGuid& guid,
                                                     const ac::MaterialRecipe& recipe) override {
    return host_.previewMaterialDraft(guid, recipe);
  }
  ac::MaterialReadResult materialReadWithMaps(const as::AssetGuid& guid) const override {
    return host_.materialReadWithMaps(guid);
  }
  ac::MaterialSaveResult materialSaveWithMaps(const ac::MaterialSave& request) override {
    return host_.materialSaveWithMaps(request);
  }
  ac::MaterialDraftPreviewResult previewMaterialDraftWithMaps(const as::AssetGuid& guid,
      const ac::MaterialRecipe& recipe) override {
    return host_.previewMaterialDraftWithMaps(guid, recipe);
  }
  ac::TextureImportStartResult metallicRoughnessImport(std::string_view name, ac::ImportMode mode) override {
    return host_.metallicRoughnessImport(name, mode);
  }
  ac::TextureImportStartResult occlusionImport(std::string_view name, ac::ImportMode mode) override {
    return host_.occlusionImport(name, mode);
  }
  ac::TextureImportStatusResult metallicRoughnessImportStatus(std::optional<ac::TextureImportId> id) const override {
    return host_.metallicRoughnessImportStatus(id);
  }
  ac::TextureImportStatusResult occlusionImportStatus(std::optional<ac::TextureImportId> id) const override {
    return host_.occlusionImportStatus(id);
  }
  ac::MaterialReadResult materialReadWithMetallicRoughness(const as::AssetGuid& guid) const override {
    return host_.materialReadWithMetallicRoughness(guid);
  }
  ac::MaterialReadResult materialReadWithOcclusion(const as::AssetGuid& guid) const override {
    return host_.materialReadWithOcclusion(guid);
  }
  ac::MaterialReadResult materialReadWithCombinedMaps(const as::AssetGuid& guid) const override {
    return host_.materialReadWithCombinedMaps(guid);
  }
  ac::MaterialSaveResult materialSaveWithMetallicRoughness(const ac::MaterialSave& request) override {
    return host_.materialSaveWithMetallicRoughness(request);
  }
  ac::MaterialSaveResult materialSaveWithOcclusion(const ac::MaterialSave& request) override {
    return host_.materialSaveWithOcclusion(request);
  }
  ac::MaterialSaveResult materialSaveWithCombinedMaps(const ac::MaterialSave& request) override {
    return host_.materialSaveWithCombinedMaps(request);
  }
  ac::MaterialDraftPreviewResult previewMaterialDraftWithMetallicRoughness(const as::AssetGuid& guid,
      const ac::MaterialRecipe& recipe) override {
    return host_.previewMaterialDraftWithMetallicRoughness(guid, recipe);
  }
  ac::MaterialDraftPreviewResult previewMaterialDraftWithOcclusion(const as::AssetGuid& guid,
      const ac::MaterialRecipe& recipe) override {
    return host_.previewMaterialDraftWithOcclusion(guid, recipe);
  }
  ac::MaterialDraftPreviewResult previewMaterialDraftWithCombinedMaps(const as::AssetGuid& guid,
      const ac::MaterialRecipe& recipe) override {
    return host_.previewMaterialDraftWithCombinedMaps(guid, recipe);
  }
 private:
  connection::AssetConnection& host_;
};
}
AssetHost::AssetHost(std::string path, AssetRebuildHost* rebuild, PreviewProvider preview)
    : state_(std::make_unique<State>(std::move(path), rebuild, std::move(preview))) {}
AssetHost::~AssetHost() = default;
void AssetHost::enableProjectReads(std::filesystem::path checkoutAssetRoot) {
  state_->projectCheckout_ = std::move(checkoutAssetRoot);
}
std::unique_ptr<connection::AssetConnection> AssetHost::connect() { return std::make_unique<BorrowedAssets>(*state_); }
const AssetHost::FrozenPrefab* AssetHost::frozenPrefab(const as::AssetGuid& guid) const {
  state_->initialize();
  const auto it = state_->prefabs_.find(guid);
  return it == state_->prefabs_.end() ? nullptr : &it->second;
}

std::shared_ptr<const as::AssetCatalog> AssetHost::catalog() const {
  state_->initialize();
  return state_->catalog_;
}
void AssetHost::beginServiceInterval() noexcept { state_->previewAdmitted_ = false; }
}  // namespace atlantis::runtime

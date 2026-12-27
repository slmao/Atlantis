#include "scene_save_as.h"
#include "prefab_projection.h"
#include "scene_recovery_store.h"

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/guid_mint.h>

#if defined(_WIN32)
#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#include <algorithm>
#include <cstring>
#include <fstream>
#include <iterator>
#include <memory>

namespace atlantis::runtime {
namespace {

namespace fs = std::filesystem;
namespace as = asset_system;
namespace ca = connection::authoring;
using Error = ca::SaveAsError;
using CopyResult = Result<ca::SavedScene, Error>;
using UnitResult = Result<ca::CreatedScene, Error>;

struct CloseHandleDeleter {
  void operator()(void* value) const { CloseHandle(value); }
};
using Handle = std::unique_ptr<void, CloseHandleDeleter>;

Handle open(const fs::path& path, DWORD access, DWORD sharing, DWORD creation, DWORD flags) {
  HANDLE handle = CreateFileW(path.c_str(), access, sharing, nullptr, creation,
                             flags | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
  return Handle(handle == INVALID_HANDLE_VALUE ? nullptr : handle);
}

bool isOrdinary(const Handle& handle, bool directory) {
  BY_HANDLE_FILE_INFORMATION info{};
  return handle && GetFileInformationByHandle(handle.get(), &info) &&
         !(info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) &&
         ((info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) == directory &&
         (directory || info.nNumberOfLinks == 1);
}

bool isCaseInsensitive(const Handle& handle) {
  FILE_CASE_SENSITIVE_INFO info{};
  return GetFileInformationByHandleEx(handle.get(), FileCaseSensitiveInfo, &info, sizeof(info)) &&
         !(info.Flags & FILE_CS_FLAG_CASE_SENSITIVE_DIR);
}

std::vector<Handle> pinParents(const fs::path& directory) {
  std::vector<Handle> pins;
  fs::path path = directory.root_path();
  if (!directory.is_absolute() || GetDriveTypeW(path.c_str()) != DRIVE_FIXED) return {};
  for (const auto& part : directory.relative_path()) {
    if (part == L"." || part == L"..") return {};
    path /= part;
    // Deny delete sharing for every parent so validation cannot be bypassed
    // by replacing a checked directory while a copy is being prepared.
    auto pin = open(path, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE, OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS);
    if (!isOrdinary(pin, true) || !isCaseInsensitive(pin)) return {};
    pins.push_back(std::move(pin));
  }
  wchar_t filesystem[16]{};
  if (pins.empty() || !GetVolumeInformationByHandleW(pins.back().get(), nullptr, 0, nullptr, nullptr, nullptr,
                                                     filesystem, 16) ||
      std::wstring_view(filesystem) != L"NTFS") return {};
  return pins;
}

bool writeNew(const fs::path& path, std::string_view contents, bool& created) {
  auto file = open(path, GENERIC_WRITE, 0, CREATE_NEW, FILE_ATTRIBUTE_NORMAL);
  created = file != nullptr;
  if (!created || contents.size() > MAXDWORD) return false;
  const auto size = static_cast<DWORD>(contents.size());
  DWORD written = 0;
  return WriteFile(file.get(), contents.data(), size, &written, nullptr) && written == size &&
         FlushFileBuffers(file.get());
}

struct TemporaryUnit {
  fs::path path;
  Handle directory;
  bool sceneCreated = false;
  bool fragmentCreated = false;
  const wchar_t* sourceLeaf = L"scene.scene.txt";
  ~TemporaryUnit() {
    if (path.empty()) return;
    if (sceneCreated) DeleteFileW((path / sourceLeaf).c_str());
    if (fragmentCreated) DeleteFileW((path / L"catalog-source.txt").c_str());
    if (isOrdinary(directory, true)) {
      FILE_DISPOSITION_INFO disposition{TRUE};
      SetFileInformationByHandle(directory.get(), FileDispositionInfo, &disposition, sizeof(disposition));
    } else if (!directory) {
      // Nothing was written before the directory was pinned. Remove only an
      // empty ordinary directory at the name this request just created.
      const DWORD attributes = GetFileAttributesW(path.c_str());
      if (attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) &&
          !(attributes & FILE_ATTRIBUTE_REPARSE_POINT)) RemoveDirectoryW(path.c_str());
    }
  }
};

struct CommitLock {
  Handle mutex;
  bool acquired = false;
  ~CommitLock() { if (acquired) ReleaseMutex(mutex.get()); }
};

Handle workspaceMutex(const Handle& root) {
  FILE_ID_INFO identity{};
  if (!GetFileInformationByHandleEx(root.get(), FileIdInfo, &identity, sizeof(identity))) return {};
  // The pinned directory identity also unifies different paths to the same workspace.
  auto name = L"Global\\Atlantis.SceneSaveAs." + std::to_wstring(identity.VolumeSerialNumber) + L".";
  constexpr wchar_t hex[] = L"0123456789abcdef";
  for (const auto byte : identity.FileId.Identifier) {
    name += hex[byte >> 4];
    name += hex[byte & 15];
  }
  return Handle(CreateMutexW(nullptr, FALSE, name.c_str()));
}

bool renameByHandle(const Handle& directory, const fs::path& target, bool replace = false) {
  const auto bytes = target.native().size() * sizeof(wchar_t);
  const auto size = offsetof(FILE_RENAME_INFO, FileName) + bytes + sizeof(wchar_t);
  auto storage = std::make_unique<std::byte[]>(size);
  auto* info = reinterpret_cast<FILE_RENAME_INFO*>(storage.get());
  info->ReplaceIfExists = replace ? TRUE : FALSE;
  info->RootDirectory = nullptr;
  info->FileNameLength = static_cast<DWORD>(bytes);
  std::memcpy(info->FileName, target.c_str(), bytes);
  return SetFileInformationByHandle(directory.get(), FileRenameInfo, info, static_cast<DWORD>(size));
}

std::optional<std::string> readCatalog(const fs::path& path) {
  std::ifstream file(path, std::ios::binary);
  if (!file) return std::nullopt;
  std::string text((std::istreambuf_iterator<char>(file)), {});
  if (file.bad()) return std::nullopt;
  return text;
}

std::optional<std::string> readFragment(const Handle& file, DWORD limit) {
  if (!isOrdinary(file, false)) return std::nullopt;
  std::string bytes(static_cast<std::size_t>(limit) + 1, '\0');
  DWORD size = 0;
  if (!ReadFile(file.get(), bytes.data(), limit + 1, &size, nullptr) || size > limit) return std::nullopt;
  bytes.resize(size);
  return bytes;
}

std::optional<std::string> readFragment(const fs::path& path, DWORD limit = 4095) {
  return readFragment(open(path, GENERIC_READ, FILE_SHARE_READ, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL), limit);
}

std::optional<Error> checkIdentity(const fs::path& root, const fs::path& catalogSource,
                                   const fs::path& cookedCatalog, const ca::CreatedScene& copy, bool prefab = false,
                                   bool replacing = false) {
  const auto sourceText = readCatalog(catalogSource);
  const auto cookedText = readCatalog(cookedCatalog);
  if (!sourceText || !cookedText) return Error::WriteFailed;
  const auto source = as::parseAssetCatalogSource(*sourceText);
  const auto cooked = as::parseAssetCatalogRecords(*cookedText);
  if (source.isErr() || cooked.isErr()) return Error::WriteFailed;
  const auto key = as::assetKey(copy.scene);
  if (key == 0) return Error::IdentityConflict;
  const auto matches = [&](auto guid, auto type, auto root, const auto& path) {
    return replacing && guid == copy.scene && type == as::CatalogAssetType::Scene &&
           root == as::CatalogRoot::Assets && path == copy.source;
  };
  for (const auto& entry : source.value().entries())
    if ((entry.guid == copy.scene || as::assetKey(entry.guid) == key ||
         (entry.root == as::CatalogRoot::Assets && entry.path == copy.source)) &&
        !matches(entry.guid, entry.type, entry.root, entry.path)) return Error::IdentityConflict;
  for (const auto& entry : cooked.value())
    if ((entry.guid == copy.scene || entry.assetId == key ||
         (entry.source.root == as::CatalogRoot::Assets && entry.source.path == copy.source)) &&
        !matches(entry.guid, entry.type, entry.source.root, entry.source.path)) return Error::IdentityConflict;

  const std::wstring_view prefix = prefab ? L"prefab_" : L"save_";
  for (const auto& item : fs::directory_iterator(root)) {
    const auto leaf = item.path().filename().wstring();
    if (leaf.size() < prefix.size() ||
        CompareStringOrdinal(leaf.data(), static_cast<int>(prefix.size()), prefix.data(),
                             static_cast<int>(prefix.size()), TRUE) != CSTR_EQUAL)
      continue;
    if (!leaf.starts_with(prefix) || !std::ranges::all_of(leaf, [](wchar_t c) { return c <= 0x7f; })) {
      if (prefab) return Error::UnsafeTarget;
      continue;
    }
    std::string siblingName(leaf.size() - prefix.size(), '\0');
    std::transform(leaf.begin() + static_cast<std::ptrdiff_t>(prefix.size()), leaf.end(), siblingName.begin(),
                   [](wchar_t c) { return static_cast<char>(c); });
    if (!ca::validSaveAsName(siblingName)) {
      if (prefab) return Error::UnsafeTarget;
      continue;
    }
    auto sibling = open(item.path(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE, OPEN_EXISTING,
                        FILE_FLAG_BACKUP_SEMANTICS);
    if (!sibling) return Error::UnsafeTarget;
    if (!isOrdinary(sibling, true)) {
      if (!prefab && isOrdinary(sibling, false)) continue;
      return Error::UnsafeTarget;
    }
    const auto fragmentPath = item.path() / L"catalog-source.txt";
    const auto attributes = GetFileAttributesW(fragmentPath.c_str());
    if (!prefab && attributes == INVALID_FILE_ATTRIBUTES && GetLastError() == ERROR_FILE_NOT_FOUND) continue;
    const auto text = readFragment(fragmentPath);
    if (!text) return Error::UnsafeTarget;
    const auto fragment = as::parseAssetCatalogSource(*text);
    if (fragment.isErr() || fragment.value().entries().size() != 1) return Error::IdentityConflict;
    const auto& entry = fragment.value().entries().front();
    if (entry.type != as::CatalogAssetType::Scene || entry.root != as::CatalogRoot::Assets ||
        entry.path != (prefab ? ca::prefabSource(siblingName) : ca::saveAsSource(siblingName)) ||
        ((entry.guid == copy.scene || as::assetKey(entry.guid) == key || entry.path == copy.source) &&
         !matches(entry.guid, entry.type, entry.root, entry.path))) return Error::IdentityConflict;
    if (prefab) {
      const auto bytes = readFragment(item.path() / L"source.scene.txt", 64 * 1024);
      if (!bytes || as::serializeAssetCatalogSource({entry}) != *text ||
          std::distance(fs::directory_iterator(item.path()), fs::directory_iterator{}) != 2)
        return Error::UnsafeTarget;
      const auto parsed = as::parseSceneSource(*bytes);
      if (parsed.isErr() || as::serializeSceneSource(parsed.value()) != *bytes ||
          !bytes->starts_with("atlantis_scene_source_version: 8\n")) return Error::UnsafeTarget;
    }
  }
  return std::nullopt;
}

}  // namespace

bool runningFromSceneDevelopmentBuild(const fs::path& runtimeDirectory) {
  std::wstring executable(32768, L'\0');
  const DWORD length = GetModuleFileNameW(nullptr, executable.data(), static_cast<DWORD>(executable.size()));
  if (length == 0 || length == executable.size()) return false;
  executable.resize(length);
  std::error_code error;
  return fs::equivalent(fs::path(executable).parent_path(), runtimeDirectory, error) && !error;
}

static UnitResult publishSceneUnit(const fs::path& assetsRoot, const fs::path& catalogSource, const fs::path& cookedCatalog,
                            std::string_view name, std::string source, std::optional<as::AssetGuid> sceneGuid,
                            const as::AssetCatalog* prefabSnapshot = nullptr) {
  const bool prefab = prefabSnapshot != nullptr;
  if (!ca::validSaveAsName(name)) return UnitResult::Err(Error::InvalidName);
  try {
    const auto scenes = (assetsRoot / L"scenes" / L"saved").make_preferred();
    const auto prefabsRoot = (assetsRoot / L"prefabs").make_preferred();
    const auto& root = prefab ? prefabsRoot : scenes;
    const auto pins = pinParents(scenes);
    if (pins.empty()) return UnitResult::Err(Error::UnsafeTarget);
    CommitLock lock{workspaceMutex(pins.back())};
    if (!lock.mutex) return UnitResult::Err(Error::WriteFailed);
    const auto acquired = WaitForSingleObject(lock.mutex.get(), 0);
    if (acquired == WAIT_TIMEOUT) return UnitResult::Err(Error::Busy);
    if (acquired != WAIT_OBJECT_0 && acquired != WAIT_ABANDONED) return UnitResult::Err(Error::WriteFailed);
    lock.acquired = true;
    if (prefab && !CreateDirectoryW(prefabsRoot.c_str(), nullptr) && GetLastError() != ERROR_ALREADY_EXISTS)
      return UnitResult::Err(Error::UnsafeTarget);
    const auto prefabAttributes = GetFileAttributesW(prefabsRoot.c_str());
    if (prefabAttributes == INVALID_FILE_ATTRIBUTES && GetLastError() != ERROR_FILE_NOT_FOUND)
      return UnitResult::Err(Error::UnsafeTarget);
    const auto prefabPins = prefabAttributes != INVALID_FILE_ATTRIBUTES ? pinParents(prefabsRoot) : std::vector<Handle>{};
    if (prefabAttributes != INVALID_FILE_ATTRIBUTES && prefabPins.empty()) return UnitResult::Err(Error::UnsafeTarget);
    const auto target = root / ((prefab ? "prefab_" : "save_") + std::string(name));
    if (GetFileAttributesW(target.c_str()) != INVALID_FILE_ATTRIBUTES) return UnitResult::Err(Error::NameConflict);

    const auto ids = as::mintAssetGuids(sceneGuid ? 1 : 2);
    ca::CreatedScene copy{sceneGuid.value_or(ids.front()), prefab ? ca::prefabSource(name) : ca::saveAsSource(name)};
    auto pending = root / (".pending-" + as::toString(ids.back()));
    if (!CreateDirectoryW(pending.c_str(), nullptr)) return UnitResult::Err(Error::WriteFailed);
    TemporaryUnit temporary{std::move(pending), {}};
    if (prefab) temporary.sourceLeaf = L"source.scene.txt";
    temporary.directory = open(temporary.path, DELETE | FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE,
                               OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS);
    if (!isOrdinary(temporary.directory, true) || !isCaseInsensitive(temporary.directory))
      return UnitResult::Err(Error::UnsafeTarget);
    const auto fragment = as::serializeAssetCatalogSource(
        {{copy.scene, as::CatalogAssetType::Scene, as::CatalogRoot::Assets, copy.source}});
    if (!writeNew(temporary.path / temporary.sourceLeaf, source, temporary.sceneCreated) ||
        !writeNew(temporary.path / L"catalog-source.txt", fragment, temporary.fragmentCreated))
      return UnitResult::Err(Error::WriteFailed);

    if (GetFileAttributesW(target.c_str()) != INVALID_FILE_ATTRIBUTES) return UnitResult::Err(Error::NameConflict);
    if (const auto error = checkIdentity(scenes, catalogSource, cookedCatalog, copy)) return UnitResult::Err(*error);
    if (!prefabPins.empty()) {
      if (const auto error = checkIdentity(prefabsRoot, catalogSource, cookedCatalog, copy, true))
        return UnitResult::Err(*error);
    }
    if (prefab) {
      const auto frozen = readFragment(temporary.path / temporary.sourceLeaf, 64 * 1024);
      if (frozen != source || readFragment(temporary.path / L"catalog-source.txt") != fragment ||
          std::distance(fs::directory_iterator(temporary.path), fs::directory_iterator{}) != 2)
        return UnitResult::Err(Error::UnsafeTarget);
      const auto parsed = as::parseSceneSource(*frozen);
      if (parsed.isErr() || !prefabs::dependencies(parsed.value(), *prefabSnapshot))
        return UnitResult::Err(Error::UnsupportedSubtree);
    }
    if (!renameByHandle(temporary.directory, target)) {
      const auto error = GetLastError();
      return UnitResult::Err(error == ERROR_ALREADY_EXISTS || error == ERROR_FILE_EXISTS ||
                            GetFileAttributesW(target.c_str()) != INVALID_FILE_ATTRIBUTES
                                ? Error::NameConflict : Error::WriteFailed);
    }
    temporary.path.clear();
    return UnitResult::Ok(std::move(copy));
  } catch (const std::exception&) {
    return UnitResult::Err(Error::WriteFailed);
  }
}

ca::PrefabUpdateResult replacePrefabSource(
    const fs::path& assetsRoot, const fs::path& catalogSource, const fs::path& cookedCatalog,
    std::string_view name, as::AssetGuid prefab, std::string_view previousSource,
    std::string_view previousRevision, std::string candidate, std::uint64_t documentRevision,
    const as::AssetCatalog& snapshot) {
  using R = ca::PrefabUpdateResult;
  constexpr DWORD maxSource = 64 * 1024;
  const auto parsed = as::parseSceneSource(candidate);
  if (candidate.size() > maxSource || parsed.isErr() || !prefabs::dependencies(parsed.value(), snapshot) ||
      as::cookSceneSource(candidate, prefab).isErr()) return R::Err(Error::UnsupportedSubtree);
  const auto revision = digestSceneBytes(candidate);
  if (!revision) return R::Err(Error::WriteFailed);
  try {
    const auto savedPins = pinParents((assetsRoot / L"scenes" / L"saved").make_preferred());
    if (savedPins.empty()) return R::Err(Error::UnsafeTarget);
    CommitLock lock{workspaceMutex(savedPins.back())};
    if (!lock.mutex) return R::Err(Error::WriteFailed);
    const auto acquired = WaitForSingleObject(lock.mutex.get(), 0);
    if (acquired == WAIT_TIMEOUT) return R::Err(Error::Busy);
    if (acquired != WAIT_OBJECT_0 && acquired != WAIT_ABANDONED) return R::Err(Error::WriteFailed);
    lock.acquired = true;

    if (!ca::validSaveAsName(name)) return R::Err(Error::IdentityConflict);
    const auto prefabsRoot = (assetsRoot / L"prefabs").make_preferred();
    const auto target = prefabsRoot / ("prefab_" + std::string(name));
    const auto targetPins = pinParents(target);
    if (targetPins.empty()) return R::Err(Error::UnsafeTarget);
    const ca::CreatedScene identity{prefab, ca::prefabSource(name)};
    const auto expectedFragment = as::serializeAssetCatalogSource(
        {{prefab, as::CatalogAssetType::Scene, as::CatalogRoot::Assets, identity.source}});
    const auto source = target / L"source.scene.txt";
    const auto fragmentPath = target / L"catalog-source.txt";
    if (const auto error = checkIdentity(prefabsRoot, catalogSource, cookedCatalog, identity, true, true))
      return R::Err(*error);
    if (readFragment(fragmentPath) != expectedFragment) return R::Err(Error::IdentityConflict);
    FILE_ID_INFO originalSource{};
    {
      const auto existing = open(source, GENERIC_READ, FILE_SHARE_READ, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL);
      if (readFragment(existing, maxSource) != previousSource ||
          !GetFileInformationByHandleEx(existing.get(), FileIdInfo, &originalSource, sizeof(originalSource)))
        return R::Err(Error::StaleSource);
    }

    ca::PrefabUpdate receipt{{prefab, identity.source, documentRevision}, std::string(previousRevision),
                             *revision, candidate != previousSource};
    if (!receipt.changed) return R::Ok(std::move(receipt));

    const auto checkout = assetsRoot.parent_path();
    const auto tmpRoot = checkout / L"tmp";
    if (!CreateDirectoryW(tmpRoot.c_str(), nullptr) && GetLastError() != ERROR_ALREADY_EXISTS)
      return R::Err(Error::WriteFailed);
    const auto tmpPins = pinParents(tmpRoot);
    FILE_ID_INFO sourceVolume{}, stageVolume{};
    if (tmpPins.empty() ||
        !GetFileInformationByHandleEx(targetPins.back().get(), FileIdInfo, &sourceVolume, sizeof(sourceVolume)) ||
        !GetFileInformationByHandleEx(tmpPins.back().get(), FileIdInfo, &stageVolume, sizeof(stageVolume)) ||
        sourceVolume.VolumeSerialNumber != stageVolume.VolumeSerialNumber) return R::Err(Error::UnsafeTarget);

    auto path = tmpRoot / ("prefab-update-" + as::toString(as::mintEntityGuid()));
    if (!CreateDirectoryW(path.c_str(), nullptr)) return R::Err(Error::WriteFailed);
    TemporaryUnit staging{std::move(path), {}};
    staging.directory = open(staging.path, DELETE | FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE,
                             OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS);
    if (!isOrdinary(staging.directory, true) || !isCaseInsensitive(staging.directory))
      return R::Err(Error::UnsafeTarget);
    const auto staged = staging.path / staging.sourceLeaf;
    if (!writeNew(staged, candidate, staging.sceneCreated)) return R::Err(Error::WriteFailed);
    const auto stagedFile = open(staged, DELETE | GENERIC_READ, FILE_SHARE_READ, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL);
    if (readFragment(stagedFile, maxSource) != candidate) return R::Err(Error::UnsafeTarget);

    if (const auto error = checkIdentity(prefabsRoot, catalogSource, cookedCatalog, identity, true, true))
      return R::Err(*error);
    const auto fragment = open(fragmentPath, GENERIC_READ, FILE_SHARE_READ, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL);
    if (readFragment(fragment, 4095) != expectedFragment) return R::Err(Error::IdentityConflict);
    {
      FILE_ID_INFO observedSource{};
      const auto existing = open(source, GENERIC_READ, FILE_SHARE_READ, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL);
      if (readFragment(existing, maxSource) != previousSource ||
          !GetFileInformationByHandleEx(existing.get(), FileIdInfo, &observedSource, sizeof(observedSource)) ||
          originalSource.VolumeSerialNumber != observedSource.VolumeSerialNumber ||
          std::memcmp(&originalSource.FileId, &observedSource.FileId, sizeof(originalSource.FileId)) != 0)
        return R::Err(Error::StaleSource);
    }
    if (renameByHandle(stagedFile, source, true)) {
      staging.sceneCreated = false;
      return R::Ok(std::move(receipt));
    }

    const auto observed = readFragment(source, maxSource);
    if (observed == candidate) {
      staging.sceneCreated = false;
      return R::Ok(std::move(receipt));
    }
    return R::Err(observed == previousSource ? Error::WriteFailed : Error::UnknownOutcome);
  } catch (const std::filesystem::filesystem_error&) {
    return R::Err(Error::WriteFailed);
  }
}

Result<ca::PrefabRegistration, ca::SaveAsError> publishPrefab(
    const fs::path& assetsRoot, const fs::path& catalogSource, const fs::path& cookedCatalog,
    std::string_view name, as::AssetGuid guid, std::string source, std::uint64_t revision,
    const as::AssetCatalog& snapshot) {
  using R = Result<ca::PrefabRegistration, ca::SaveAsError>;
  const auto parsed = as::parseSceneSource(source);
  if (source.size() > 64 * 1024 || parsed.isErr() || !prefabs::dependencies(parsed.value(), snapshot) ||
      as::cookSceneSource(source, guid).isErr()) return R::Err(Error::UnsupportedSubtree);
  auto unit = publishSceneUnit(assetsRoot, catalogSource, cookedCatalog, name, std::move(source), guid, &snapshot);
  if (unit.isErr()) return R::Err(unit.error());
  return R::Ok({guid, std::move(unit.value().source), revision});
}

CopyResult publishSceneCopy(const fs::path& assetsRoot, const fs::path& catalogSource, const fs::path& cookedCatalog,
                            std::string_view name, std::string source, std::uint64_t documentRevision) {
  auto unit = publishSceneUnit(assetsRoot, catalogSource, cookedCatalog, name, std::move(source), std::nullopt);
  if (unit.isErr()) return CopyResult::Err(unit.error());
  return CopyResult::Ok({unit.value().scene, std::move(unit.value().source), documentRevision});
}

Result<ca::CreatedScene, ca::CreateSceneError> publishSceneStarter(
    const fs::path& assetsRoot, const fs::path& catalogSource, const fs::path& cookedCatalog,
    std::string_view name, as::AssetGuid scene, std::string source) {
  using E = ca::CreateSceneError;
  using R = Result<ca::CreatedScene, E>;
  auto unit = publishSceneUnit(assetsRoot, catalogSource, cookedCatalog, name, std::move(source), scene);
  if (unit.isOk()) return R::Ok(std::move(unit.value()));
  switch (unit.error()) {
    case Error::InvalidName: return R::Err(E::InvalidName);
    case Error::UnsafeTarget: return R::Err(E::UnsafeTarget);
    case Error::Busy: return R::Err(E::Busy);
    case Error::NameConflict: return R::Err(E::NameConflict);
    case Error::IdentityConflict: return R::Err(E::IdentityConflict);
    default: return R::Err(E::WriteFailed);
  }
}

}  // namespace atlantis::runtime
#else
namespace atlantis::runtime {

connection::authoring::PrefabUpdateResult replacePrefabSource(
    const std::filesystem::path&, const std::filesystem::path&, const std::filesystem::path&, std::string_view,
    asset_system::AssetGuid, std::string_view, std::string_view, std::string, std::uint64_t,
    const asset_system::AssetCatalog&) {
  return connection::authoring::PrefabUpdateResult::Err(connection::authoring::SaveAsError::Unsupported);
}

bool runningFromSceneDevelopmentBuild(const std::filesystem::path&) { return false; }

Result<connection::authoring::SavedScene, connection::authoring::SaveAsError> publishSceneCopy(
    const std::filesystem::path&, const std::filesystem::path&, const std::filesystem::path&, std::string_view,
    std::string, std::uint64_t) {
  return Result<connection::authoring::SavedScene, connection::authoring::SaveAsError>::Err(
      connection::authoring::SaveAsError::Unsupported);
}

Result<connection::authoring::CreatedScene, connection::authoring::CreateSceneError> publishSceneStarter(
    const std::filesystem::path&, const std::filesystem::path&, const std::filesystem::path&, std::string_view,
    asset_system::AssetGuid, std::string) {
  return Result<connection::authoring::CreatedScene, connection::authoring::CreateSceneError>::Err(
      connection::authoring::CreateSceneError::Unsupported);
}

Result<connection::authoring::PrefabRegistration, connection::authoring::SaveAsError> publishPrefab(
    const std::filesystem::path&, const std::filesystem::path&, const std::filesystem::path&, std::string_view,
    asset_system::AssetGuid, std::string, std::uint64_t, const asset_system::AssetCatalog&) {
  return Result<connection::authoring::PrefabRegistration, connection::authoring::SaveAsError>::Err(
      connection::authoring::SaveAsError::Unsupported);
}

}  // namespace atlantis::runtime
#endif

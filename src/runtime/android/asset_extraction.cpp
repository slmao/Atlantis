#include "asset_extraction.h"

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/log.h>
#include <atlantis/shader_system/shader_manifest.h>

#include <android/asset_manager.h>

#include <sys/stat.h>

#include <cstddef>
#include <fstream>
#include <set>
#include <sstream>
#include <vector>

namespace atlantis::runtime::android_detail {

namespace {

// Creates every missing intermediate directory in filePath's own
// directory portion (everything before its last '/') -- POSIX mkdir()
// is not itself recursive, and relativePath may contain subdirectories
// (e.g. "shaders/minimal_renderer/..."). Ignores an individual mkdir()
// failure (most commonly EEXIST, since an earlier extraction may have
// already created a shared parent directory) -- any failure that
// actually matters surfaces as the subsequent file write failing
// visibly.
void makeDirectoriesFor(const std::string& filePath) {
  for (std::size_t i = 0; i < filePath.size(); ++i) {
    if (filePath[i] == '/' && i > 0) {
      const std::string parent = filePath.substr(0, i);
      ::mkdir(parent.c_str(), 0770);
    }
  }
}

[[nodiscard]] bool fileExistsWithSize(const std::string& path, long long expectedSize) {
  struct stat info {};
  if (::stat(path.c_str(), &info) != 0) {
    return false;
  }
  return static_cast<long long>(info.st_size) == expectedSize;
}

}  // namespace

std::string extractAsset(AAssetManager* mgr, const std::string& internalDataPath, const std::string& relativePath) {
  const std::string destination = internalDataPath + "/" + relativePath;

  AAsset* asset = AAssetManager_open(mgr, relativePath.c_str(), AASSET_MODE_STREAMING);
  if (asset == nullptr) {
    ATLANTIS_LOG_ERROR("extractAsset(): failed to open packaged asset {}", relativePath);
    return {};
  }

  const off64_t length = AAsset_getLength64(asset);
  if (fileExistsWithSize(destination, static_cast<long long>(length))) {
    AAsset_close(asset);
    return destination;
  }

  std::vector<std::byte> buffer(static_cast<std::size_t>(length));
  std::size_t totalRead = 0;
  while (totalRead < buffer.size()) {
    const int readResult = AAsset_read(asset, buffer.data() + totalRead, buffer.size() - totalRead);
    if (readResult <= 0) {
      break;
    }
    totalRead += static_cast<std::size_t>(readResult);
  }
  AAsset_close(asset);

  if (totalRead != buffer.size()) {
    ATLANTIS_LOG_ERROR("extractAsset(): short read for packaged asset {} ({} of {} bytes)", relativePath, totalRead,
                        buffer.size());
    return {};
  }

  makeDirectoriesFor(destination);

  std::ofstream out(destination, std::ios::binary | std::ios::trunc);
  if (!out.is_open()) {
    ATLANTIS_LOG_ERROR("extractAsset(): failed to open destination file {}", destination);
    return {};
  }
  out.write(reinterpret_cast<const char*>(buffer.data()), static_cast<std::streamsize>(buffer.size()));
  if (!out) {
    ATLANTIS_LOG_ERROR("extractAsset(): failed to write destination file {}", destination);
    return {};
  }

  return destination;
}

std::string extractCatalogClosure(AAssetManager* mgr, const std::string& internalDataPath,
                                   const std::string& relativePath) {
  AAsset* asset = AAssetManager_open(mgr, relativePath.c_str(), AASSET_MODE_STREAMING);
  if (asset == nullptr) {
    ATLANTIS_LOG_ERROR("extractCatalogClosure(): failed to open packaged catalog {}", relativePath);
    return {};
  }
  const off64_t length = AAsset_getLength64(asset);
  std::string content(static_cast<std::size_t>(length), '\0');
  std::size_t totalRead = 0;
  while (totalRead < content.size()) {
    const int readResult = AAsset_read(asset, content.data() + totalRead, content.size() - totalRead);
    if (readResult <= 0) {
      break;
    }
    totalRead += static_cast<std::size_t>(readResult);
  }
  AAsset_close(asset);
  if (totalRead != content.size()) {
    ATLANTIS_LOG_ERROR("extractCatalogClosure(): short read for packaged catalog {}", relativePath);
    return {};
  }

  const auto records = atlantis::asset_system::parseAssetCatalogRecords(content);
  if (records.isErr()) {
    ATLANTIS_LOG_ERROR("extractCatalogClosure(): packaged catalog {} does not parse", relativePath);
    return {};
  }

  // The catalog's locations are relative to the catalog's own directory;
  // the packaged catalog sits at the assets root, so each location is also
  // the packaged asset's own relative path.
  const std::size_t slash = relativePath.rfind('/');
  const std::string catalogDirectory = slash == std::string::npos ? std::string() : relativePath.substr(0, slash + 1);
  bool ok = true;
  for (const atlantis::asset_system::AssetCatalogRecord& record : records.value()) {
    for (const std::string& location : {record.artifact, record.metadata}) {
      if (extractAsset(mgr, internalDataPath, catalogDirectory + location).empty()) {
        ok = false;
      }
    }
  }
  if (!ok) {
    return {};
  }

  const std::string destination = internalDataPath + "/" + relativePath;
  makeDirectoriesFor(destination);
  std::ofstream out(destination, std::ios::binary | std::ios::trunc);
  if (!out.is_open()) {
    ATLANTIS_LOG_ERROR("extractCatalogClosure(): failed to open destination file {}", destination);
    return {};
  }
  out << content;
  if (!out) {
    ATLANTIS_LOG_ERROR("extractCatalogClosure(): failed to write destination file {}", destination);
    return {};
  }
  return destination;
}

std::string extractShaderManifest(AAssetManager* mgr, const std::string& internalDataPath,
                                  const std::string& relativePath) {
  const std::string destination = extractAsset(mgr, internalDataPath, relativePath);
  if (destination.empty()) {
    return {};
  }
  const auto manifestResult = atlantis::shader_system::loadShaderManifest(destination);
  if (manifestResult.isErr()) {
    ATLANTIS_LOG_ERROR("extractShaderManifest(): packaged shader manifest {} does not parse", relativePath);
    return {};
  }
  const std::size_t slash = relativePath.rfind('/');
  const std::string shaderDirectory = slash == std::string::npos ? std::string() : relativePath.substr(0, slash + 1);
  std::set<std::string> uniqueFiles;
  for (const auto* entry : manifestResult.value().entriesInGroup("android")) {
    uniqueFiles.insert(entry->vertexSpirv);
    uniqueFiles.insert(entry->vertexReflection);
    uniqueFiles.insert(entry->fragmentSpirv);
    uniqueFiles.insert(entry->fragmentReflection);
  }
  // Spec 0343 / ADR 0377 D3: extract mobile Forward ProbeWorld compute shaders tagged "android".
  for (const auto* entry : manifestResult.value().computeEntriesInGroup("android")) {
    uniqueFiles.insert(entry->computeSpirv);
    uniqueFiles.insert(entry->computeReflection);
  }
  bool ok = true;
  for (const std::string& file : uniqueFiles) {
    if (extractAsset(mgr, internalDataPath, shaderDirectory + file).empty()) {
      ok = false;
    }
  }
  return ok ? destination : std::string{};
}

}  // namespace atlantis::runtime::android_detail

#include <atlantis/shader_system/shader_manifest.h>

#include <algorithm>
#include <cmath>
#include <fstream>
#include <limits>
#include <sstream>
#include <unordered_set>

#include "json_parser.h"
#include "json_value.h"

namespace atlantis::shader_system {

namespace {

using detail::JsonValue;
using LoadResult = atlantis::Result<ShaderManifest, ShaderManifestLoadError>;

[[nodiscard]] std::optional<std::uint32_t> readUint32(const JsonValue& value) {
  if (!value.isNumber()) return std::nullopt;
  const double raw = value.asNumber();
  if (raw < 0.0 || std::floor(raw) != raw) return std::nullopt;
  if (raw > static_cast<double>(std::numeric_limits<std::uint32_t>::max())) return std::nullopt;
  return static_cast<std::uint32_t>(raw);
}

// Strict portable relative-path check (ADR-0031 / Spec 0197 R4):
// non-empty, forward-slash only, not absolute, no Windows drive prefix, no ".." segment.
[[nodiscard]] bool isSafeRelativeManifestPath(std::string_view text) {
  if (text.empty()) return false;
  if (text.front() == '/' || text.front() == '\\') return false;
  if (text.find('\\') != std::string_view::npos) return false;
  if (text.find(':') != std::string_view::npos) return false;
  std::size_t start = 0;
  while (start < text.size()) {
    const std::size_t slash = text.find('/', start);
    const std::string_view segment =
        slash == std::string_view::npos ? text.substr(start) : text.substr(start, slash - start);
    if (segment.empty() || segment == "." || segment == "..") return false;
    if (slash == std::string_view::npos) break;
    start = slash + 1;
  }
  return true;
}

[[nodiscard]] std::optional<std::string> readRequiredString(const JsonValue& object, const std::string& key,
                                                            bool& missing) {
  const JsonValue* field = object.find(key);
  if (field == nullptr) {
    missing = true;
    return std::nullopt;
  }
  if (!field->isString()) return std::nullopt;
  return field->asString();
}

}  // namespace

bool operator==(const ShaderManifestEntry& lhs, const ShaderManifestEntry& rhs) {
  return lhs.id == rhs.id && lhs.vertexSpirv == rhs.vertexSpirv && lhs.vertexReflection == rhs.vertexReflection &&
         lhs.fragmentSpirv == rhs.fragmentSpirv && lhs.fragmentReflection == rhs.fragmentReflection &&
         lhs.groups == rhs.groups;
}

bool operator==(const ComputeShaderManifestEntry& lhs, const ComputeShaderManifestEntry& rhs) {
  return lhs.id == rhs.id && lhs.computeSpirv == rhs.computeSpirv && lhs.computeReflection == rhs.computeReflection &&
         lhs.groups == rhs.groups;
}

const ShaderManifestEntry* ShaderManifest::find(std::string_view id) const noexcept {
  for (const auto& entry : entries) {
    if (entry.id == id) return &entry;
  }
  return nullptr;
}

std::optional<std::filesystem::path> ShaderManifest::resolveVertexSpirv(std::string_view id) const {
  const auto* entry = find(id);
  if (entry == nullptr) return std::nullopt;
  return rootDirectory / std::filesystem::path(entry->vertexSpirv);
}

std::optional<std::filesystem::path> ShaderManifest::resolveVertexReflection(std::string_view id) const {
  const auto* entry = find(id);
  if (entry == nullptr) return std::nullopt;
  return rootDirectory / std::filesystem::path(entry->vertexReflection);
}

std::optional<std::filesystem::path> ShaderManifest::resolveFragmentSpirv(std::string_view id) const {
  const auto* entry = find(id);
  if (entry == nullptr) return std::nullopt;
  return rootDirectory / std::filesystem::path(entry->fragmentSpirv);
}

std::optional<std::filesystem::path> ShaderManifest::resolveFragmentReflection(std::string_view id) const {
  const auto* entry = find(id);
  if (entry == nullptr) return std::nullopt;
  return rootDirectory / std::filesystem::path(entry->fragmentReflection);
}

std::vector<const ShaderManifestEntry*> ShaderManifest::entriesInGroup(std::string_view group) const {
  std::vector<const ShaderManifestEntry*> matched;
  for (const auto& entry : entries) {
    if (std::find(entry.groups.begin(), entry.groups.end(), group) != entry.groups.end()) {
      matched.push_back(&entry);
    }
  }
  return matched;
}

const ComputeShaderManifestEntry* ShaderManifest::findCompute(std::string_view id) const noexcept {
  for (const auto& entry : computeEntries) {
    if (entry.id == id) return &entry;
  }
  return nullptr;
}

std::optional<std::filesystem::path> ShaderManifest::resolveComputeSpirv(std::string_view id) const {
  const auto* entry = findCompute(id);
  if (entry == nullptr) return std::nullopt;
  return rootDirectory / std::filesystem::path(entry->computeSpirv);
}

std::optional<std::filesystem::path> ShaderManifest::resolveComputeReflection(std::string_view id) const {
  const auto* entry = findCompute(id);
  if (entry == nullptr) return std::nullopt;
  return rootDirectory / std::filesystem::path(entry->computeReflection);
}

std::vector<const ComputeShaderManifestEntry*> ShaderManifest::computeEntriesInGroup(std::string_view group) const {
  std::vector<const ComputeShaderManifestEntry*> matched;
  for (const auto& entry : computeEntries) {
    if (std::find(entry.groups.begin(), entry.groups.end(), group) != entry.groups.end()) {
      matched.push_back(&entry);
    }
  }
  return matched;
}

atlantis::Result<ShaderManifest, ShaderManifestLoadError> loadShaderManifest(
    const std::filesystem::path& manifestPath) {
  std::ifstream file(manifestPath, std::ios::binary);
  if (!file.is_open()) return LoadResult::Err(ShaderManifestLoadError::FileNotFound);

  std::ostringstream buffer;
  buffer << file.rdbuf();
  if (file.bad()) return LoadResult::Err(ShaderManifestLoadError::FileReadFailed);

  auto parsed = detail::parseJson(buffer.str());
  if (parsed.isErr()) return LoadResult::Err(ShaderManifestLoadError::MalformedJson);
  const JsonValue& root = parsed.value();
  if (!root.isObject()) return LoadResult::Err(ShaderManifestLoadError::MalformedJson);

  const JsonValue* schemaVersionField = root.find("schemaVersion");
  const JsonValue* entriesField = root.find("entries");
  if (schemaVersionField == nullptr || entriesField == nullptr) {
    return LoadResult::Err(ShaderManifestLoadError::MissingRequiredField);
  }
  const auto schemaVersion = readUint32(*schemaVersionField);
  if (!schemaVersion.has_value() || !entriesField->isArray()) {
    return LoadResult::Err(ShaderManifestLoadError::MalformedJson);
  }
  if (*schemaVersion == 0 || static_cast<int>(*schemaVersion) > ShaderManifest::kCurrentSchemaVersion) {
    return LoadResult::Err(ShaderManifestLoadError::UnsupportedSchemaVersion);
  }

  ShaderManifest manifest;
  manifest.schemaVersion = static_cast<int>(*schemaVersion);
  manifest.rootDirectory = manifestPath.parent_path();

  std::unordered_set<std::string> seenIds;
  for (const JsonValue& item : entriesField->asArray()) {
    if (!item.isObject()) return LoadResult::Err(ShaderManifestLoadError::MalformedJson);
    bool missing = false;
    auto id = readRequiredString(item, "id", missing);
    auto vertexSpirv = readRequiredString(item, "vertexSpirv", missing);
    auto vertexReflection = readRequiredString(item, "vertexReflection", missing);
    auto fragmentSpirv = readRequiredString(item, "fragmentSpirv", missing);
    auto fragmentReflection = readRequiredString(item, "fragmentReflection", missing);
    if (missing) return LoadResult::Err(ShaderManifestLoadError::MissingRequiredField);
    if (!id || !vertexSpirv || !vertexReflection || !fragmentSpirv || !fragmentReflection || id->empty()) {
      return LoadResult::Err(ShaderManifestLoadError::MalformedJson);
    }
    if (!seenIds.insert(*id).second) {
      return LoadResult::Err(ShaderManifestLoadError::DuplicateEntryId);
    }
    if (!isSafeRelativeManifestPath(*vertexSpirv) || !isSafeRelativeManifestPath(*vertexReflection) ||
        !isSafeRelativeManifestPath(*fragmentSpirv) || !isSafeRelativeManifestPath(*fragmentReflection)) {
      return LoadResult::Err(ShaderManifestLoadError::InvalidRelativePath);
    }

    ShaderManifestEntry entry;
    entry.id = std::move(*id);
    entry.vertexSpirv = std::move(*vertexSpirv);
    entry.vertexReflection = std::move(*vertexReflection);
    entry.fragmentSpirv = std::move(*fragmentSpirv);
    entry.fragmentReflection = std::move(*fragmentReflection);

    if (const JsonValue* groupsField = item.find("groups"); groupsField != nullptr) {
      if (!groupsField->isArray()) return LoadResult::Err(ShaderManifestLoadError::MalformedJson);
      for (const JsonValue& groupVal : groupsField->asArray()) {
        if (!groupVal.isString() || groupVal.asString().empty()) {
          return LoadResult::Err(ShaderManifestLoadError::MalformedJson);
        }
        entry.groups.push_back(groupVal.asString());
      }
    }
    manifest.entries.push_back(std::move(entry));
  }

  if (const JsonValue* computeField = root.find("computeEntries"); computeField != nullptr) {
    if (!computeField->isArray()) return LoadResult::Err(ShaderManifestLoadError::MalformedJson);
    std::unordered_set<std::string> seenComputeIds;
    for (const JsonValue& item : computeField->asArray()) {
      if (!item.isObject()) return LoadResult::Err(ShaderManifestLoadError::MalformedJson);
      bool missing = false;
      auto id = readRequiredString(item, "id", missing);
      auto computeSpirv = readRequiredString(item, "computeSpirv", missing);
      auto computeReflection = readRequiredString(item, "computeReflection", missing);
      if (missing) return LoadResult::Err(ShaderManifestLoadError::MissingRequiredField);
      if (!id || !computeSpirv || !computeReflection || id->empty()) {
        return LoadResult::Err(ShaderManifestLoadError::MalformedJson);
      }
      if (!seenComputeIds.insert(*id).second) {
        return LoadResult::Err(ShaderManifestLoadError::DuplicateEntryId);
      }
      if (!isSafeRelativeManifestPath(*computeSpirv) || !isSafeRelativeManifestPath(*computeReflection)) {
        return LoadResult::Err(ShaderManifestLoadError::InvalidRelativePath);
      }
      ComputeShaderManifestEntry entry;
      entry.id = std::move(*id);
      entry.computeSpirv = std::move(*computeSpirv);
      entry.computeReflection = std::move(*computeReflection);
      if (const JsonValue* groupsField = item.find("groups"); groupsField != nullptr) {
        if (!groupsField->isArray()) return LoadResult::Err(ShaderManifestLoadError::MalformedJson);
        for (const JsonValue& groupVal : groupsField->asArray()) {
          if (!groupVal.isString() || groupVal.asString().empty()) {
            return LoadResult::Err(ShaderManifestLoadError::MalformedJson);
          }
          entry.groups.push_back(groupVal.asString());
        }
      }
      manifest.computeEntries.push_back(std::move(entry));
    }
  }

  return LoadResult::Ok(std::move(manifest));
}

}  // namespace atlantis::shader_system

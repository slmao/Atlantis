#pragma once

#include <filesystem>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

#include <atlantis/result.h>

namespace atlantis::shader_system {

// Spec 0197 / ADR 0238 D3: one logical shader program entry in the portable
// build-generated shader_manifest.json. All four paths are portable forward-
// slash relative paths resolved against ShaderManifest::rootDirectory.
struct ShaderManifestEntry {
  std::string id;
  std::string vertexSpirv;
  std::string vertexReflection;
  std::string fragmentSpirv;
  std::string fragmentReflection;
  std::vector<std::string> groups;
};

[[nodiscard]] bool operator==(const ShaderManifestEntry& lhs, const ShaderManifestEntry& rhs);

enum class ShaderManifestLoadError {
  FileNotFound,
  FileReadFailed,
  MalformedJson,
  MissingRequiredField,
  UnsupportedSchemaVersion,
  DuplicateEntryId,
  InvalidRelativePath,
};

struct ComputeShaderManifestEntry {
  std::string id;
  std::string computeSpirv;
  std::string computeReflection;
  std::vector<std::string> groups;
};

[[nodiscard]] bool operator==(const ComputeShaderManifestEntry& lhs, const ComputeShaderManifestEntry& rhs);

struct ShaderManifest {
  static constexpr int kCurrentSchemaVersion = 1;

  int schemaVersion = kCurrentSchemaVersion;
  std::filesystem::path rootDirectory;
  std::vector<ShaderManifestEntry> entries;
  std::vector<ComputeShaderManifestEntry> computeEntries;

  [[nodiscard]] const ShaderManifestEntry* find(std::string_view id) const noexcept;
  [[nodiscard]] std::optional<std::filesystem::path> resolveVertexSpirv(std::string_view id) const;
  [[nodiscard]] std::optional<std::filesystem::path> resolveVertexReflection(std::string_view id) const;
  [[nodiscard]] std::optional<std::filesystem::path> resolveFragmentSpirv(std::string_view id) const;
  [[nodiscard]] std::optional<std::filesystem::path> resolveFragmentReflection(std::string_view id) const;
  [[nodiscard]] std::vector<const ShaderManifestEntry*> entriesInGroup(std::string_view group) const;

  [[nodiscard]] const ComputeShaderManifestEntry* findCompute(std::string_view id) const noexcept;
  [[nodiscard]] std::optional<std::filesystem::path> resolveComputeSpirv(std::string_view id) const;
  [[nodiscard]] std::optional<std::filesystem::path> resolveComputeReflection(std::string_view id) const;
  [[nodiscard]] std::vector<const ComputeShaderManifestEntry*> computeEntriesInGroup(std::string_view group) const;
};

[[nodiscard]] atlantis::Result<ShaderManifest, ShaderManifestLoadError> loadShaderManifest(
    const std::filesystem::path& manifestPath);

}  // namespace atlantis::shader_system

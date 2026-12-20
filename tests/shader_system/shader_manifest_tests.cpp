// Spec 0197 / ADR 0238 D3: unit tests for ShaderManifest loading, path validation, and group queries.
#include <atlantis/shader_system/shader_manifest.h>

#include <filesystem>
#include <fstream>
#include <set>
#include <string>

#include <catch2/catch_test_macros.hpp>

using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;
using atlantis::shader_system::ShaderManifestLoadError;

namespace {

[[nodiscard]] std::filesystem::path writeManifestFixture(const char* label, const std::string& content) {
  const auto dir = std::filesystem::temp_directory_path() / "atlantis_shader_manifest_tests";
  std::filesystem::create_directories(dir);
  const auto path = dir / (std::string(label) + ".json");
  std::ofstream out(path, std::ios::binary | std::ios::trunc);
  out << content;
  return path;
}

}  // namespace

TEST_CASE("loadShaderManifest() parses valid entries, resolves relative paths, and filters groups",
          "[shader_system][shader_manifest]") {
  const auto path = writeManifestFixture("valid_manifest", R"({
    "schemaVersion": 1,
    "entries": [
      {
        "id": "pbr_ibl",
        "vertexSpirv": "pbr_ibl/pbr_ibl.vert.spv",
        "vertexReflection": "pbr_ibl/pbr_ibl.vert.refl.json",
        "fragmentSpirv": "pbr_ibl/pbr_ibl.frag.spv",
        "fragmentReflection": "pbr_ibl/pbr_ibl.frag.refl.json",
        "groups": ["core", "android"]
      },
      {
        "id": "pbr_ibl_occlusion",
        "vertexSpirv": "pbr_ibl/pbr_ibl.vert.spv",
        "vertexReflection": "pbr_ibl/pbr_ibl.vert.refl.json",
        "fragmentSpirv": "pbr_ibl/pbr_ibl_occlusion.frag.spv",
        "fragmentReflection": "pbr_ibl/pbr_ibl_occlusion.frag.refl.json",
        "groups": ["core", "android"]
      },
      {
        "id": "deferred/resolve_0",
        "vertexSpirv": "ambient_occlusion/ambient_occlusion.vert.spv",
        "vertexReflection": "ambient_occlusion/ambient_occlusion.vert.refl.json",
        "fragmentSpirv": "deferred_opaque_probe/deferred_resolve_0.frag.spv",
        "fragmentReflection": "deferred_opaque_probe/deferred_resolve_0.frag.refl.json",
        "groups": ["windows_deferred"]
      }
    ]
  })");

  const auto loaded = loadShaderManifest(path);
  REQUIRE(loaded.isOk());
  const ShaderManifest& manifest = loaded.value();
  CHECK(manifest.schemaVersion == 1);
  CHECK(manifest.rootDirectory == path.parent_path());
  REQUIRE(manifest.entries.size() == 3);

  const auto* occ = manifest.find("pbr_ibl_occlusion");
  REQUIRE(occ != nullptr);
  CHECK(occ->vertexSpirv == "pbr_ibl/pbr_ibl.vert.spv");
  CHECK(manifest.resolveVertexSpirv("pbr_ibl_occlusion") == path.parent_path() / "pbr_ibl/pbr_ibl.vert.spv");
  CHECK(manifest.resolveFragmentSpirv("pbr_ibl_occlusion") ==
        path.parent_path() / "pbr_ibl/pbr_ibl_occlusion.frag.spv");
  CHECK_FALSE(manifest.resolveFragmentSpirv("nonexistent").has_value());

  const auto androidEntries = manifest.entriesInGroup("android");
  REQUIRE(androidEntries.size() == 2);
  const auto deferredEntries = manifest.entriesInGroup("windows_deferred");
  REQUIRE(deferredEntries.size() == 1);
  CHECK(deferredEntries[0]->id == "deferred/resolve_0");

  std::filesystem::remove(path);
}

TEST_CASE("loadShaderManifest() rejects invalid manifests, duplicate IDs, and unsafe paths",
          "[shader_system][shader_manifest]") {
  SECTION("missing file") {
    const auto res = loadShaderManifest(std::filesystem::temp_directory_path() / "does_not_exist_manifest.json");
    REQUIRE(res.isErr());
    CHECK(res.error() == ShaderManifestLoadError::FileNotFound);
  }

  SECTION("unsupported schemaVersion") {
    const auto path = writeManifestFixture("future_version", R"({"schemaVersion": 99, "entries": []})");
    const auto res = loadShaderManifest(path);
    REQUIRE(res.isErr());
    CHECK(res.error() == ShaderManifestLoadError::UnsupportedSchemaVersion);
    std::filesystem::remove(path);
  }

  SECTION("duplicate entry id") {
    const auto path = writeManifestFixture("dup_id", R"({
      "schemaVersion": 1,
      "entries": [
        {"id": "a", "vertexSpirv": "a/a.vert.spv", "vertexReflection": "a/a.vert.refl.json",
         "fragmentSpirv": "a/a.frag.spv", "fragmentReflection": "a/a.frag.refl.json"},
        {"id": "a", "vertexSpirv": "a/b.vert.spv", "vertexReflection": "a/b.vert.refl.json",
         "fragmentSpirv": "a/b.frag.spv", "fragmentReflection": "a/b.frag.refl.json"}
      ]
    })");
    const auto res = loadShaderManifest(path);
    REQUIRE(res.isErr());
    CHECK(res.error() == ShaderManifestLoadError::DuplicateEntryId);
    std::filesystem::remove(path);
  }

  SECTION("path traversal rejected") {
    const auto path = writeManifestFixture("traversal", R"({
      "schemaVersion": 1,
      "entries": [
        {"id": "a", "vertexSpirv": "../escape.vert.spv", "vertexReflection": "a/a.vert.refl.json",
         "fragmentSpirv": "a/a.frag.spv", "fragmentReflection": "a/a.frag.refl.json"}
      ]
    })");
    const auto res = loadShaderManifest(path);
    REQUIRE(res.isErr());
    CHECK(res.error() == ShaderManifestLoadError::InvalidRelativePath);
    std::filesystem::remove(path);
  }

  SECTION("absolute Windows drive path rejected") {
    const auto path = writeManifestFixture("abs_drive", R"({
      "schemaVersion": 1,
      "entries": [
        {"id": "a", "vertexSpirv": "D:/build/a.vert.spv", "vertexReflection": "a/a.vert.refl.json",
         "fragmentSpirv": "a/a.frag.spv", "fragmentReflection": "a/a.frag.refl.json"}
      ]
    })");
    const auto res = loadShaderManifest(path);
    REQUIRE(res.isErr());
    CHECK(res.error() == ShaderManifestLoadError::InvalidRelativePath);
    std::filesystem::remove(path);
  }
}

#ifdef ATLANTIS_SHADER_MANIFEST_PATH
TEST_CASE("Built shader_manifest.json is complete, portable, and obeys Spec 0197 artifact budgets",
          "[shader_system][shader_manifest][audit]") {
  const auto loaded = loadShaderManifest(ATLANTIS_SHADER_MANIFEST_PATH);
  REQUIRE(loaded.isOk());
  const ShaderManifest& manifest = loaded.value();
  CHECK(manifest.schemaVersion == 1);
  REQUIRE(manifest.entries.size() >= 100);

  std::set<std::string> uniqueVertexSpirv;
  std::set<std::string> uniqueFragmentSpirv;
  for (const auto& entry : manifest.entries) {
    CHECK(entry.id.find("without_specular") == std::string::npos);
    CHECK(entry.id.find("deferred_copy") == std::string::npos);
    const auto vSpv = manifest.resolveVertexSpirv(entry.id);
    const auto vRefl = manifest.resolveVertexReflection(entry.id);
    const auto fSpv = manifest.resolveFragmentSpirv(entry.id);
    const auto fRefl = manifest.resolveFragmentReflection(entry.id);
    REQUIRE(vSpv.has_value());
    REQUIRE(vRefl.has_value());
    REQUIRE(fSpv.has_value());
    REQUIRE(fRefl.has_value());
    CHECK(std::filesystem::exists(*vSpv));
    CHECK(std::filesystem::exists(*vRefl));
    CHECK(std::filesystem::exists(*fSpv));
    CHECK(std::filesystem::exists(*fRefl));
    uniqueVertexSpirv.insert(entry.vertexSpirv);
    uniqueFragmentSpirv.insert(entry.fragmentSpirv);
  }

  // Spec 0197 / ADR 0238 artifact governance budgets, extended by Spec 0247 (+7 instanced) and Spec 0249 (+7 skinned):
  // <= 54 unique vertex SPIR-Vs and <= 207 total unique SPIR-Vs across the full registry (0 duplicated fragments).
  CHECK(uniqueVertexSpirv.size() <= 54);
  CHECK(uniqueVertexSpirv.size() + uniqueFragmentSpirv.size() <= 207);

  // Spec 0247 / ADR 0288 D3: all 7 canonical instanced vertex-only variants exist and reuse canonical fragments.
  for (const char* id : {"instanced/minimal_mesh", "instanced/unlit_textured", "instanced/lit_pbr",
                         "instanced/lit_pbr_normal_map", "instanced/shadow_cast", "instanced/shadow_cast_clip",
                         "instanced/shadow_cast_mask"}) {
    const auto* entry = manifest.find(id);
    REQUIRE(entry != nullptr);
    CHECK(entry->vertexSpirv.starts_with("instanced/"));
    CHECK_FALSE(entry->fragmentSpirv.starts_with("instanced/"));
  }

  // Spec 0249 / ADR 0290 D3: all 7 canonical skinned vertex-only variants exist and reuse canonical fragments.
  for (const char* id : {"skinned/minimal_mesh", "skinned/unlit_textured", "skinned/lit_pbr",
                         "skinned/lit_pbr_normal_map", "skinned/shadow_cast", "skinned/shadow_cast_clip",
                         "skinned/shadow_cast_mask"}) {
    const auto* entry = manifest.find(id);
    REQUIRE(entry != nullptr);
    CHECK(entry->vertexSpirv.starts_with("skinned/"));
    CHECK_FALSE(entry->fragmentSpirv.starts_with("skinned/"));
  }

  // Android group closure check: every entry in "android" must resolve cleanly to existing files.
  // Spec 0230 adds shadow_cast/mask (40 -> 41); Spec 0238 adds ui_batch (41 -> 42);
  // Spec 0247 adds 7 instanced vertex variants (42 -> 49); Spec 0249 adds 7 skinned vertex variants (49 -> 56).
  const auto androidEntries = manifest.entriesInGroup("android");
  CHECK(androidEntries.size() == 56);
  for (const auto* entry : androidEntries) {
    CHECK(entry->id.find("deferred/") == std::string::npos);
    CHECK(entry->id.find("diagnostic/") == std::string::npos);
  }
}
#endif

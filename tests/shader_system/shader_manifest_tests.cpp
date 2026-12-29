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
  CHECK(manifest.computeEntries.empty());

  std::filesystem::remove(path);
}

TEST_CASE("loadShaderManifest() parses optional computeEntries and rejects invalid compute entries",
          "[shader_system][shader_manifest][compute]") {
  const auto path = writeManifestFixture("valid_compute_manifest", R"({
    "schemaVersion": 1,
    "entries": [],
    "computeEntries": [
      {
        "id": "compute/smoke_buffer_add",
        "computeSpirv": "compute_smoke/compute_smoke_buffer_add.comp.spv",
        "computeReflection": "compute_smoke/compute_smoke_buffer_add.comp.refl.json",
        "groups": ["windows_compute"]
      }
    ]
  })");
  const auto loaded = loadShaderManifest(path);
  REQUIRE(loaded.isOk());
  const auto& manifest = loaded.value();
  REQUIRE(manifest.computeEntries.size() == 1);
  CHECK(manifest.findCompute("compute/smoke_buffer_add") != nullptr);
  CHECK(manifest.resolveComputeSpirv("compute/smoke_buffer_add") ==
        path.parent_path() / "compute_smoke/compute_smoke_buffer_add.comp.spv");
  CHECK(manifest.resolveComputeReflection("compute/smoke_buffer_add") ==
        path.parent_path() / "compute_smoke/compute_smoke_buffer_add.comp.refl.json");
  CHECK(manifest.computeEntriesInGroup("windows_compute").size() == 1);
  std::filesystem::remove(path);

  const auto dupPath = writeManifestFixture("dup_compute_id", R"({
    "schemaVersion": 1,
    "entries": [],
    "computeEntries": [
      {"id": "c/a", "computeSpirv": "a/a.comp.spv", "computeReflection": "a/a.comp.refl.json"},
      {"id": "c/a", "computeSpirv": "a/b.comp.spv", "computeReflection": "a/b.comp.refl.json"}
    ]
  })");
  const auto dupRes = loadShaderManifest(dupPath);
  REQUIRE(dupRes.isErr());
  CHECK(dupRes.error() == ShaderManifestLoadError::DuplicateEntryId);
  std::filesystem::remove(dupPath);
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

  // Spec 0197..0355 artifact budgets:
  // <= 67 unique vertex SPIR-Vs, <= 279 total graphics SPIR-Vs (+1 sky/procedural_sky FS).
  CHECK(uniqueVertexSpirv.size() <= 67);
  CHECK(uniqueVertexSpirv.size() + uniqueFragmentSpirv.size() <= 279);

  // Spec 0247 / ADR 0288 D3: all 7 canonical instanced vertex-only variants exist and reuse canonical fragments.
  for (const char* id : {"instanced/minimal_mesh", "instanced/unlit_textured", "instanced/lit_pbr",
                         "instanced/lit_pbr_normal_map", "instanced/shadow_cast", "instanced/shadow_cast_clip",
                         "instanced/shadow_cast_mask"}) {
    const auto* entry = manifest.find(id);
    REQUIRE(entry != nullptr);
    CHECK(entry->vertexSpirv.starts_with("instanced/"));
    CHECK_FALSE(entry->fragmentSpirv.starts_with("instanced/"));
  }

  // Spec 0251 / ADR 0291 D3: all 7 canonical skinned vertex-only variants exist and reuse canonical fragments.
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
  // Spec 0247 adds 7 instanced vertex variants (42 -> 49); Spec 0251 adds 7 skinned vertex variants (49 -> 56);
  // Spec 0274/0281 add projected_decal + water_surface (56 -> 58);
  // Specs 0291-0295 add 5 Android VFX shaders (vfx_particle, vfx_particle_soft, vfx_ribbon, vfx_ribbon_soft, vfx_mesh; 58 -> 63; vfx_gpu_particle stays Windows-only with vfx/gpu_sim).
  // Spec 0313 adds 2 Android terrain splat shaders (pbr_terrain_splat_ibl, pbr_terrain_splat_direct_lit; 63 -> 65; deferred/terrain_splat stays Windows-only).
  // Spec 0339 adds 2 Android terrain array shaders (pbr_terrain_splat_array_ibl, pbr_terrain_splat_array_direct_lit; 65 -> 67; deferred/terrain_splat_array & terrain_base_blend stay desktop-only).
  // Spec 0343 adds 1 Android filmic output transform fragment shader (output_transform_filmic; 67 -> 68).
  // Spec 0345 adds 20 existing Forward PBR ProbeWorld GI fragment variants (deferred/probe_gi/*; 68 -> 88, +0 VS) and
  // 3 existing ProbeWorld compute shaders (roma_rotate, light_surfaces, world_probe_update_scene; 0 -> 3) to "android".
  // Spec 0355 adds 1 Android procedural sky fragment variant (sky/procedural_sky; 88 -> 89, +0 VS).
  const auto androidEntries = manifest.entriesInGroup("android");
  CHECK(androidEntries.size() == 89);
  CHECK(manifest.find("output_transform_filmic") != nullptr);
  CHECK(manifest.find("sky/procedural_sky") != nullptr);
  std::size_t androidProbeGiCount = 0;
  for (const auto* entry : androidEntries) {
    const bool isForwardProbeGi = entry->id.rfind("deferred/probe_gi/", 0) == 0;
    if (isForwardProbeGi) {
      ++androidProbeGiCount;
    } else {
      CHECK(entry->id.find("deferred/") == std::string::npos);
    }
    CHECK(entry->id.find("diagnostic/") == std::string::npos);
  }
  CHECK(androidProbeGiCount == 20);

  // Spec 0256 / ADR 0294 + Spec 0345 / ADR 0379: audit additive computeEntries and Android's 3 ProbeWorld compute shaders.
  std::set<std::string> uniqueComputeSpirv;
  for (const auto& entry : manifest.computeEntries) {
    const auto cSpv = manifest.resolveComputeSpirv(entry.id);
    const auto cRefl = manifest.resolveComputeReflection(entry.id);
    REQUIRE(cSpv.has_value());
    REQUIRE(cRefl.has_value());
    CHECK(std::filesystem::exists(*cSpv));
    CHECK(std::filesystem::exists(*cRefl));
    uniqueComputeSpirv.insert(entry.computeSpirv);
  }
  const auto androidComputeEntries = manifest.computeEntriesInGroup("android");
  CHECK(androidComputeEntries.size() == 3);
  std::set<std::string> androidComputeIds;
  for (const auto* entry : androidComputeEntries) androidComputeIds.insert(entry->id);
  CHECK(androidComputeIds ==
        std::set<std::string>{"diffuse_gi/roma_rotate", "diffuse_gi/light_surfaces", "diffuse_gi/world_probe_update_scene"});
  CHECK(uniqueComputeSpirv.size() <= 21);
#ifdef _WIN32
  CHECK(manifest.findCompute("compute/smoke_buffer_add") != nullptr);
  CHECK(manifest.findCompute("volumetric_fog/inject") != nullptr);
  CHECK(manifest.findCompute("volumetric_fog/integrate") != nullptr);
  CHECK(manifest.find("volumetric_fog/compose") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/roma_rotate") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/world_probe_update") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/screen_probe_update") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/light_surfaces") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/world_probe_update_scene") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/screen_probe_update_scene") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/screen_probe_filter") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/surfel_tile_depth") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/surfel_maintain") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/surfel_tile_prefix") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/surfel_bin_scatter") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/surfel_spawn") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/surfel_light") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/surfel_spatial_filter") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/specular_gi_trace") != nullptr);
  CHECK(manifest.findCompute("diffuse_gi/specular_gi_filter") != nullptr);
  CHECK(manifest.findCompute("vfx/gpu_sim") != nullptr);
  CHECK(manifest.find("deferred/specular_gi_compose") != nullptr);
  CHECK(manifest.find("deferred/pbr_decal_accum") != nullptr);
  CHECK(manifest.find("deferred/pbr_decal_apply_surface") != nullptr);
  CHECK(manifest.find("deferred/pbr_decal_apply_shading") != nullptr);
  CHECK(manifest.find("deferred/motion_vectors_rigid") != nullptr);
  CHECK(manifest.find("deferred/motion_vectors_rigid_mask") != nullptr);
  CHECK(manifest.find("deferred/motion_vectors_skinned") != nullptr);
  CHECK(manifest.find("deferred/motion_vectors_skinned_mask") != nullptr);
  CHECK(manifest.find("deferred/water_surface_gi") != nullptr);
  for (const char* id : {"deferred/vfx_particle_gi", "deferred/vfx_particle_soft_gi", "deferred/vfx_ribbon_gi",
                         "deferred/vfx_ribbon_soft_gi", "deferred/vfx_mesh_gi", "deferred/vfx_gpu_particle_gi"}) {
    CHECK(manifest.find(id) != nullptr);
  }
  for (const char* id : {"deferred/probe_gi/pbr_ibl", "deferred/probe_gi/local_shadow/pbr_ibl",
                         "deferred/probe_gi/pbr_direct_lit", "deferred/probe_gi/local_shadow/pbr_direct_lit"}) {
    CHECK(manifest.find(id) != nullptr);
  }
  for (const char* id : {"deferred/resolve_gi_0", "deferred/resolve_gi_1", "deferred/resolve_gi_2",
                         "deferred/resolve_gi_3", "deferred/resolve_gi_5", "deferred/resolve_gi_7"}) {
    CHECK(manifest.find(id) != nullptr);
  }
  CHECK(manifest.find("deferred/world_probe_compose") == nullptr);
#endif
}
#endif

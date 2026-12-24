#include <atlantis/asset_system/asset_catalog.h>

#include <atlantis/asset_system/asset_metadata.h>
#include <atlantis/asset_system/cook_scene.h>
#include <atlantis/asset_system/cook_texture.h>
#include <atlantis/asset_system/material_metadata.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/scene_artifact.h>
#include <atlantis/asset_system/scene_metadata.h>
#include <atlantis/asset_system/scene_source.h>
#include <atlantis/asset_system/texture_artifact.h>
#include <atlantis/asset_system/texture_metadata.h>
#include <atlantis/asset_system/vfx_metadata.h>

#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <atomic>
#include <filesystem>
#include <fstream>
#include <random>
#include <string>
#include <vector>

using namespace atlantis::asset_system;

namespace {

namespace fs = std::filesystem;

const std::string gProcessTag = std::to_string(std::random_device{}());
std::atomic<int> gScratchCounter{0};

struct TempDirGuard {
  fs::path path;
  explicit TempDirGuard(const std::string& label)
      : path(fs::temp_directory_path() / "atlantis_asset_catalog_tests" /
             (label + "_" + gProcessTag + "_" + std::to_string(gScratchCounter.fetch_add(1)))) {
    fs::create_directories(path);
  }
  ~TempDirGuard() {
    std::error_code ec;
    fs::remove_all(path, ec);
  }
  TempDirGuard(const TempDirGuard&) = delete;
  TempDirGuard& operator=(const TempDirGuard&) = delete;
};

[[nodiscard]] AssetGuid guidOf(std::string_view key) {
  return deriveAssetGuid(parseAssetGuid("00470047-0047-4047-8047-004700470047").value(), key);
}

void writeText(const fs::path& path, const std::string& text) {
  fs::create_directories(path.parent_path());
  std::ofstream out(path, std::ios::binary | std::ios::trunc);
  out << text;
}

[[nodiscard]] std::string sidecarText(CatalogAssetType type, const AssetGuid& guid) {
  switch (type) {
    case CatalogAssetType::Mesh: {
      AssetMetadata metadata;
      metadata.assetGuid = guid;
      metadata.assetId = assetKey(guid);
      metadata.sourceLogicalPath = "meshes/m.mesh.txt";
      metadata.importerVersion = "test/1";
      metadata.assetType = "static_mesh";
      metadata.vertexCount = 3;
      metadata.indexCount = 3;
      metadata.vertexStrideBytes = kMeshArtifactVertexStrideBytes;
      return serializeAssetMetadata(metadata);
    }
    case CatalogAssetType::Texture: {
      TextureMetadata metadata;
      metadata.assetGuid = guid;
      metadata.assetId = assetKey(guid);
      metadata.sourceLogicalPath = "textures/t.png";
      metadata.width = 4;
      metadata.height = 4;
      metadata.channelsInFile = 4;
      return serializeTextureMetadata(metadata);
    }
    case CatalogAssetType::Material: {
      MaterialMetadata metadata;
      metadata.assetGuid = guid;
      metadata.assetId = assetKey(guid);
      metadata.sourceLogicalPath = "materials/m.material.txt";
      metadata.textureAsset = 1;
      return serializeMaterialMetadata(metadata);
    }
    case CatalogAssetType::Scene: {
      SceneMetadata metadata;
      metadata.assetGuid = guid;
      metadata.schemaVersion = kSceneArtifactSchemaVersion;
      metadata.nodeCount = 1;
      return serializeSceneMetadata(metadata);
    }
    case CatalogAssetType::Vfx: {
      VfxMetadata metadata;
      metadata.assetGuid = guid;
      metadata.assetId = assetKey(guid);
      metadata.sourceLogicalPath = "vfx/test.vfx.json";
      metadata.artifactSchema = 2;
      metadata.emitterCount = 1;
      metadata.parameterCount = 0;
      metadata.tickHz = 60;
      return serializeVfxMetadata(metadata);
    }
    case CatalogAssetType::Environment:
    case CatalogAssetType::GltfImport:
      break;
  }
  return {};
}

// A record for assets:<key> whose artifact and real sidecar sit under
// `dir`; its sidecar is written here, carrying the record's own GUID.
[[nodiscard]] AssetCatalogRecord makeRecord(const fs::path& dir, CatalogAssetType type, const std::string& key,
                                            std::vector<AssetGuid> dependencies = {}) {
  AssetCatalogRecord record;
  record.guid = guidOf(key);
  record.assetId = assetKey(record.guid);
  record.type = type;
  record.source = CatalogSourceId{CatalogRoot::Assets, key, ""};
  record.artifact = (dir / (key + ".bin")).generic_string();
  record.metadata = (dir / (key + ".meta.txt")).generic_string();
  record.artifactSchema = 1;
  record.tool = "test/1";
  record.dependencies = std::move(dependencies);
  writeText(record.metadata, sidecarText(type, record.guid));
  return record;
}

[[nodiscard]] std::string writeFragment(const fs::path& path, std::vector<AssetCatalogRecord> records) {
  writeText(path, serializeAssetCatalog(std::move(records)));
  return path.string();
}

[[nodiscard]] AssetCatalogSource catalogSourceOf(const std::vector<CatalogSourceEntry>& entries) {
  auto parsed = parseAssetCatalogSource(serializeAssetCatalogSource(entries));
  REQUIRE(parsed.isOk());
  return std::move(parsed.value());
}

// A small valid build: scene -> {mesh, material}, material -> texture, each
// declared and in the catalog source, one fragment per record.
struct Build {
  fs::path dir;
  std::vector<AssetCatalogRecord> records;
  std::vector<CatalogSourceEntry> sourceEntries;
  std::vector<AssetDeclaration> declarations;

  explicit Build(const fs::path& root) : dir(root) {
    const AssetCatalogRecord texture = makeRecord(dir, CatalogAssetType::Texture, "t");
    const AssetCatalogRecord material = makeRecord(dir, CatalogAssetType::Material, "mat", {texture.guid});
    const AssetCatalogRecord mesh = makeRecord(dir, CatalogAssetType::Mesh, "mesh");
    const AssetCatalogRecord scene =
        makeRecord(dir, CatalogAssetType::Scene, "scene", {mesh.guid, material.guid});
    records = {texture, material, mesh, scene};
    for (const AssetCatalogRecord& record : records) {
      sourceEntries.push_back(CatalogSourceEntry{record.guid, record.type, CatalogRoot::Assets, record.source.path});
      declarations.push_back(AssetDeclaration{record.type, CatalogRoot::Assets, record.source.path});
    }
  }

  [[nodiscard]] AssetCatalogRecord& byKey(const std::string& key) {
    for (AssetCatalogRecord& record : records) {
      if (record.source.path == key) return record;
    }
    FAIL("no record " << key);
    return records.front();
  }

  // Writes one fragment per record and assembles with `source`.
  [[nodiscard]] atlantis::Result<AssembledAssetCatalog, AssetCatalogAssemblyFailure> assemble(
      const AssetCatalogSource& source, std::vector<AssetCatalogClosureRequest> closures = {}) {
    AssetCatalogAssemblyRequest request;
    request.catalogSource = &source;
    request.declarations = declarations;
    for (const AssetCatalogRecord& record : records) {
      request.fragmentPaths.push_back(
          writeFragment(dir / "fragments" / (toString(record.guid) + ".catalog.txt"), {record}));
    }
    request.outPath = (dir / "asset_catalog.txt").string();
    request.closures = std::move(closures);
    return assembleAssetCatalog(request);
  }

  [[nodiscard]] atlantis::Result<AssembledAssetCatalog, AssetCatalogAssemblyFailure> assemble() {
    const AssetCatalogSource source = catalogSourceOf(sourceEntries);
    return assemble(source);
  }
};

void addTable(Build& build, const std::string& key) {
  auto record = makeRecord(build.dir, CatalogAssetType::Texture, key);
  record.artifactSchema = kLookLutTextureArtifactSchemaVersion;
  std::string cube = "LUT_3D_SIZE 33\n";
  for (std::size_t i = 0; i < kLookLutSize * kLookLutSize * kLookLutSize; ++i) cube += "0 0 0\n";
  REQUIRE(cookLookLut(cube, key, record.guid, record.artifact, record.metadata).isOk());
  build.sourceEntries.push_back({record.guid, record.type, CatalogRoot::Assets, key});
  build.declarations.push_back({record.type, CatalogRoot::Assets, key});
  build.records.push_back(record);
}

void cookCamera(AssetCatalogRecord& scene, const std::string& reference, bool dof = false, bool coverage = false,
                bool black = false, bool pcf = false) {
  scene.artifactSchema = pcf ? kSceneShadowPcfArtifactSchemaVersion : black ? kSceneBlackSkyArtifactSchemaVersion : coverage ? kSceneShadowCoverageArtifactSchemaVersion
                                 : dof ? kSceneDepthOfFieldArtifactSchemaVersion : kSceneLookLutArtifactSchemaVersion;
  scene.sourceSchema = pcf ? kSceneShadowPcfSourceVersion : black ? kSceneBlackSkySourceVersion : coverage ? kSceneShadowCoverageSourceVersion
                               : dof ? kSceneDepthOfFieldSourceVersion : kSceneLookLutSourceVersion;
  std::string text = "atlantis_scene_source_version: " + std::to_string(*scene.sourceSchema) +
                     "\nnode_count: " + (coverage || pcf ? "2" : "1") +
                     "\nactive_camera: 1\n" + (black ? "sky_background: black\n" : "") +
                     "node: node_id=1 guid=00470047-0000-4000-8000-000000000001 parent=none position=0 0 0 "
                     "rotation=0 0 0 scale=1 1 1 camera_fov_y=1 camera_near_z=0.1 camera_far_z=100 "
                     "camera_exposure_ev=0" + reference;
  if (dof) text += " depth_of_field=on 6 0.15 1.32";
  text += "\n";
  if (coverage || pcf) {
    text += "node: node_id=2 guid=00470047-0000-4000-8000-000000000002 parent=none position=0 0 0 "
            "rotation=0 0 0 scale=1 1 1 light=directional color=1 1 1 intensity=1";
    if (coverage) text += " shadow_width=32";
    if (pcf) text += " shadow_pcf=1";
    text += "\n";
  }
  const auto cooked = cookSceneSource(text, scene.guid);
  REQUIRE(cooked.isOk());
  REQUIRE(writeCookedScene(cooked.value(), scene.artifact, scene.metadata).isOk());
}

void requireFailure(const atlantis::Result<AssembledAssetCatalog, AssetCatalogAssemblyFailure>& result,
                    AssetCatalogAssemblyError expected) {
  REQUIRE(result.isErr());
  INFO("subject: " << result.error().subject);
  CHECK(toString(result.error().error) == toString(expected));
  CHECK_FALSE(result.error().subject.empty());
}

}  // namespace

TEST_CASE("A catalog record round-trips through its text form", "[asset_system][asset_catalog]") {
  AssetCatalogRecord record;
  record.guid = guidOf("scene");
  record.assetId = assetKey(record.guid);
  record.type = CatalogAssetType::Scene;
  record.source = CatalogSourceId{CatalogRoot::Content, "bistro/bistro.gltf", "scene"};
  record.artifact = "C:/build dir/bistro/cooked/bistro.ascene";
  record.metadata = "C:/build dir/bistro/cooked/bistro.ascene.meta.txt";
  record.artifactSchema = 7;
  record.sourceSchema = 7;
  record.tool = "atlantis-asset-cooker/1";
  record.dependencies = {guidOf("b"), guidOf("a"), guidOf("b")};

  const std::string text = serializeAssetCatalog({record});
  const auto parsed = parseAssetCatalogRecords(text);
  REQUIRE(parsed.isOk());
  REQUIRE(parsed.value().size() == 1);
  const AssetCatalogRecord& back = parsed.value()[0];
  CHECK(back.guid == record.guid);
  CHECK(back.assetId == record.assetId);
  CHECK(back.type == CatalogAssetType::Scene);
  CHECK(toString(back.source) == "content:bistro/bistro.gltf#scene");
  CHECK(back.artifact == record.artifact);
  CHECK(back.metadata == record.metadata);
  CHECK(back.artifactSchema == 7);
  CHECK(back.sourceSchema == std::optional<std::uint32_t>(7));
  CHECK(back.tool == record.tool);
  // Serialization sorts and de-duplicates the dependencies.
  std::vector<AssetGuid> expected = {guidOf("a"), guidOf("b")};
  std::sort(expected.begin(), expected.end());
  CHECK(back.dependencies == expected);
  CHECK(serializeAssetCatalog(parsed.value()) == text);
}

TEST_CASE("A record with no source schema and no dependencies writes none and deps=0",
          "[asset_system][asset_catalog]") {
  AssetCatalogRecord record;
  record.guid = guidOf("t");
  record.assetId = assetKey(record.guid);
  record.type = CatalogAssetType::Texture;
  record.source = CatalogSourceId{CatalogRoot::Assets, "textures/t.png", ""};
  record.artifact = "assets/t.atex";
  record.metadata = "assets/t.atex.meta.txt";
  record.artifactSchema = 3;
  record.tool = "atlantis-asset-cooker/1";
  CHECK(formatAssetCatalogRecord(record) ==
        "record: guid=" + toString(record.guid) + " asset_id=" + toHexString(record.assetId) +
            " type=texture source=assets:textures/t.png artifact=assets/t.atex metadata=assets/t.atex.meta.txt "
            "artifact_schema=3 source_schema=none tool=atlantis-asset-cooker/1 deps=0");
}

TEST_CASE("serializeAssetCatalog orders records by GUID", "[asset_system][asset_catalog]") {
  TempDirGuard dir("order");
  const Build build(dir.path);
  const auto parsed = parseAssetCatalogRecords(serializeAssetCatalog(build.records));
  REQUIRE(parsed.isOk());
  REQUIRE(parsed.value().size() == 4);
  for (std::size_t i = 1; i < parsed.value().size(); ++i) CHECK(parsed.value()[i - 1].guid < parsed.value()[i].guid);
}

TEST_CASE("parseAssetCatalogRecords rejects a malformed catalog", "[asset_system][asset_catalog]") {
  AssetCatalogRecord record;
  record.guid = guidOf("t");
  record.assetId = assetKey(record.guid);
  record.type = CatalogAssetType::Texture;
  record.source = CatalogSourceId{CatalogRoot::Assets, "textures/t.png", ""};
  record.artifact = "t.atex";
  record.metadata = "t.atex.meta.txt";
  record.artifactSchema = 3;
  record.tool = "x/1";
  const std::string line = formatAssetCatalogRecord(record);
  const auto withLine = [](const std::string& recordLine) {
    return "atlantis_asset_catalog_version: 1\nrecord_count: 1\n" + recordLine + "\n";
  };
  const auto replaced = [&line](std::string_view from, std::string_view to) {
    std::string text = line;
    const std::size_t at = text.find(from);
    REQUIRE(at != std::string::npos);
    text.replace(at, from.size(), to);
    return text;
  };

  CHECK(parseAssetCatalogRecords(withLine(line)).isOk());
  CHECK(parseAssetCatalogRecords("atlantis_asset_catalog_version: 2\nrecord_count: 0\n").error() ==
        AssetCatalogParseError::UnknownVersion);
  CHECK(parseAssetCatalogRecords("atlantis_asset_catalog_version: 1\nrecord_count: 2\n" + line + "\n").error() ==
        AssetCatalogParseError::RecordCountMismatch);
  CHECK(parseAssetCatalogRecords(withLine(replaced("type=texture", "type=gltf_import"))).error() ==
        AssetCatalogParseError::MalformedRecord);
  CHECK(parseAssetCatalogRecords(withLine(replaced(" asset_id=" + toHexString(record.assetId), " asset_id=12"))).error() ==
        AssetCatalogParseError::MalformedRecord);
  CHECK(parseAssetCatalogRecords(withLine(replaced("assets:textures/t.png", "assets:textures\\t.png"))).error() ==
        AssetCatalogParseError::MalformedRecord);
  CHECK(parseAssetCatalogRecords(withLine(replaced("textures/t.png", "textures/t.png#"))).error() ==
        AssetCatalogParseError::MalformedRecord);
  CHECK(parseAssetCatalogRecords(withLine(replaced("deps=0", "deps=1"))).error() ==
        AssetCatalogParseError::MalformedRecord);
  CHECK(parseAssetCatalogRecords(withLine(replaced(" tool=x/1", " tool="))).error() ==
        AssetCatalogParseError::MalformedRecord);

  const AssetGuid lowDep = std::min(guidOf("a"), guidOf("b"));
  const AssetGuid highDep = std::max(guidOf("a"), guidOf("b"));
  CHECK(parseAssetCatalogRecords(
            withLine(replaced("deps=0", "deps=2 " + toString(lowDep) + " " + toString(highDep))))
            .isOk());
  CHECK(parseAssetCatalogRecords(
            withLine(replaced("deps=0", "deps=2 " + toString(highDep) + " " + toString(lowDep))))
            .error() == AssetCatalogParseError::Unsorted);
  CHECK(parseAssetCatalogRecords(
            withLine(replaced("deps=0", "deps=2 " + toString(lowDep) + " " + toString(lowDep))))
            .error() == AssetCatalogParseError::Unsorted);

  AssetCatalogRecord other = record;
  other.guid = guidOf("u");
  other.assetId = assetKey(other.guid);
  const AssetCatalogRecord& low = record.guid < other.guid ? record : other;
  const AssetCatalogRecord& high = record.guid < other.guid ? other : record;
  CHECK(parseAssetCatalogRecords("atlantis_asset_catalog_version: 1\nrecord_count: 2\n" +
                                 formatAssetCatalogRecord(high) + "\n" + formatAssetCatalogRecord(low) + "\n")
            .error() == AssetCatalogParseError::Unsorted);
}

TEST_CASE("parseAssetDeclarations reads type, root and path per line", "[asset_system][asset_catalog]") {
  const auto declarations = parseAssetDeclarations("mesh\tassets\tmeshes/a.mesh.txt\r\n\ngltf_import\tcontent\tb/b.gltf\n");
  REQUIRE(declarations.has_value());
  REQUIRE(declarations->size() == 2);
  CHECK((*declarations)[0].type == CatalogAssetType::Mesh);
  CHECK((*declarations)[1].root == CatalogRoot::Content);
  CHECK((*declarations)[1].path == "b/b.gltf");
  CHECK_FALSE(parseAssetDeclarations("mesh\tassets\n").has_value());
  CHECK_FALSE(parseAssetDeclarations("blob\tassets\tx\n").has_value());
}

TEST_CASE("Assembly merges fragments into one GUID-ordered catalog with relative locations",
          "[asset_system][asset_catalog]") {
  TempDirGuard dir("assemble");
  Build build(dir.path);
  const auto result = build.assemble();
  REQUIRE(result.isOk());
  CHECK(result.value().recordCount == 4);
  CHECK(result.value().undeclaredSourceEntries == 0);

  const auto parsed = parseAssetCatalogRecords(result.value().catalogText);
  REQUIRE(parsed.isOk());
  REQUIRE(parsed.value().size() == 4);
  for (const AssetCatalogRecord& record : parsed.value()) {
    INFO(record.artifact);
    CHECK(record.artifact == record.source.path + ".bin");
    CHECK(record.metadata == record.source.path + ".meta.txt");
  }
  CHECK(result.value().catalogText == serializeAssetCatalog(parsed.value()));
}

TEST_CASE("A catalog-source entry no declaration names is counted, not an error",
          "[asset_system][asset_catalog]") {
  TempDirGuard dir("content_gated");
  Build build(dir.path);
  std::vector<CatalogSourceEntry> entries = build.sourceEntries;
  entries.push_back(CatalogSourceEntry{guidOf("bistro"), CatalogAssetType::GltfImport, CatalogRoot::Content,
                                       "bistro/bistro.gltf"});
  const AssetCatalogSource source = catalogSourceOf(entries);
  const auto result = build.assemble(source);
  REQUIRE(result.isOk());
  CHECK(result.value().undeclaredSourceEntries == 1);
}

TEST_CASE("A closure catalog holds exactly the scene's transitive set, located from its own directory",
          "[asset_system][asset_catalog]") {
  TempDirGuard dir("closure");
  Build build(dir.path / "data");
  build.records.push_back(makeRecord(build.dir, CatalogAssetType::Texture, "unrelated"));
  build.sourceEntries.push_back(
      CatalogSourceEntry{build.records.back().guid, CatalogAssetType::Texture, CatalogRoot::Assets, "unrelated"});
  build.declarations.push_back(AssetDeclaration{CatalogAssetType::Texture, CatalogRoot::Assets, "unrelated"});
  const AssetCatalogSource source = catalogSourceOf(build.sourceEntries);
  const AssetGuid scene = build.byKey("scene").guid;

  const auto result =
      build.assemble(source, {AssetCatalogClosureRequest{scene, (dir.path / "closure.catalog.txt").string()}});
  REQUIRE(result.isOk());
  REQUIRE(result.value().closureTexts.size() == 1);
  const auto closure = parseAssetCatalogRecords(result.value().closureTexts[0]);
  REQUIRE(closure.isOk());
  std::vector<std::string> keys;
  for (const AssetCatalogRecord& record : closure.value()) {
    keys.push_back(record.source.path);
    CHECK(record.artifact == "data/" + record.source.path + ".bin");
  }
  std::sort(keys.begin(), keys.end());
  CHECK(keys == std::vector<std::string>{"mat", "mesh", "scene", "t"});
  CHECK(result.value().recordCount == 5);
}

TEST_CASE("Assembly fails with FragmentUnreadable for a missing fragment", "[asset_system][asset_catalog]") {
  TempDirGuard dir("fragment_unreadable");
  Build build(dir.path);
  const AssetCatalogSource source = catalogSourceOf(build.sourceEntries);
  AssetCatalogAssemblyRequest request;
  request.catalogSource = &source;
  request.fragmentPaths = {(dir.path / "missing.catalog.txt").string()};
  request.outPath = (dir.path / "asset_catalog.txt").string();
  requireFailure(assembleAssetCatalog(request), AssetCatalogAssemblyError::FragmentUnreadable);
}

TEST_CASE("Assembly fails with MalformedFragment for unparseable text or a relative location",
          "[asset_system][asset_catalog]") {
  TempDirGuard dir("malformed_fragment");
  Build build(dir.path);
  const AssetCatalogSource source = catalogSourceOf(build.sourceEntries);
  AssetCatalogAssemblyRequest request;
  request.catalogSource = &source;
  request.outPath = (dir.path / "asset_catalog.txt").string();

  writeText(dir.path / "bad.catalog.txt", "not a catalog\n");
  request.fragmentPaths = {(dir.path / "bad.catalog.txt").string()};
  requireFailure(assembleAssetCatalog(request), AssetCatalogAssemblyError::MalformedFragment);

  AssetCatalogRecord relative = build.byKey("t");
  relative.artifact = "t.bin";
  request.fragmentPaths = {writeFragment(dir.path / "relative.catalog.txt", {relative})};
  requireFailure(assembleAssetCatalog(request), AssetCatalogAssemblyError::MalformedFragment);
}

TEST_CASE("Assembly fails with DuplicateGuid when two fragments carry one GUID", "[asset_system][asset_catalog]") {
  TempDirGuard dir("duplicate_guid");
  Build build(dir.path);
  build.records.push_back(build.byKey("mesh"));
  requireFailure(build.assemble(), AssetCatalogAssemblyError::DuplicateGuid);
}

TEST_CASE("The key check reports DuplicateAssetId for an injected shared key", "[asset_system][asset_catalog]") {
  const std::vector<detail::AssetKeyEntry> entries = {{7, "a"}, {8, "b"}, {7, "c"}};
  const auto result = detail::checkAssetKeys(entries);
  REQUIRE(result.isErr());
  CHECK(result.error().error == AssetCatalogAssemblyError::DuplicateAssetId);
  CHECK(result.error().subject == "a and c");
  const std::vector<detail::AssetKeyEntry> distinct = {{7, "a"}, {8, "b"}};
  CHECK(detail::checkAssetKeys(distinct).isOk());
}

TEST_CASE("The key check reports ZeroAssetId for an injected zero key", "[asset_system][asset_catalog]") {
  const std::vector<detail::AssetKeyEntry> entries = {{7, "a"}, {0, "b"}};
  const auto result = detail::checkAssetKeys(entries);
  REQUIRE(result.isErr());
  CHECK(result.error().error == AssetCatalogAssemblyError::ZeroAssetId);
  CHECK(result.error().subject == "b");
}

TEST_CASE("Assembly fails with AssetIdMismatch when asset_id is not the GUID's key", "[asset_system][asset_catalog]") {
  TempDirGuard dir("asset_id_mismatch");
  Build build(dir.path);
  build.byKey("mesh").assetId ^= 1;
  requireFailure(build.assemble(), AssetCatalogAssemblyError::AssetIdMismatch);
}

TEST_CASE("Assembly fails with DanglingDependency for a dependency with no record", "[asset_system][asset_catalog]") {
  TempDirGuard dir("dangling");
  Build build(dir.path);
  build.byKey("scene").dependencies.push_back(guidOf("nowhere"));
  requireFailure(build.assemble(), AssetCatalogAssemblyError::DanglingDependency);
}

TEST_CASE("Assembly fails with DependencyTypeMismatch outside scene->mesh/material and material->texture",
          "[asset_system][asset_catalog]") {
  {
    TempDirGuard dir("dependency_type_scene");
    Build build(dir.path);
    build.byKey("scene").dependencies.push_back(build.byKey("t").guid);
    requireFailure(build.assemble(), AssetCatalogAssemblyError::DependencyTypeMismatch);
  }
  {
    TempDirGuard dir("dependency_type_mesh");
    Build build(dir.path);
    build.byKey("mesh").dependencies.push_back(build.byKey("t").guid);
    requireFailure(build.assemble(), AssetCatalogAssemblyError::DependencyTypeMismatch);
  }
}

TEST_CASE("Assembly fails with DeclarationNotInCatalog for a declaration without a source entry",
          "[asset_system][asset_catalog]") {
  TempDirGuard dir("declaration_missing");
  Build build(dir.path);
  build.declarations.push_back(AssetDeclaration{CatalogAssetType::Mesh, CatalogRoot::Assets, "meshes/new.mesh.txt"});
  requireFailure(build.assemble(), AssetCatalogAssemblyError::DeclarationNotInCatalog);
}

TEST_CASE("Assembly fails with DeclarationTypeMismatch when a declaration's type differs from its entry",
          "[asset_system][asset_catalog]") {
  TempDirGuard dir("declaration_type");
  Build build(dir.path);
  build.declarations[0].type = CatalogAssetType::Environment;
  requireFailure(build.assemble(), AssetCatalogAssemblyError::DeclarationTypeMismatch);
}

TEST_CASE("Assembly fails with SidecarGuidMismatch when the sidecar records another GUID",
          "[asset_system][asset_catalog]") {
  TempDirGuard dir("sidecar_guid");
  Build build(dir.path);
  const AssetCatalogRecord& mesh = build.byKey("mesh");
  writeText(mesh.metadata, sidecarText(CatalogAssetType::Mesh, guidOf("someone else")));
  requireFailure(build.assemble(), AssetCatalogAssemblyError::SidecarGuidMismatch);
}

TEST_CASE("Assembly fails with LocationEscapesCatalog for a location outside the catalog's directory",
          "[asset_system][asset_catalog]") {
  TempDirGuard dir("escapes");
  Build build(dir.path / "inner");
  AssetCatalogRecord& texture = build.byKey("t");
  const fs::path outside = dir.path / "t.outside.bin";
  texture.artifact = outside.generic_string();
  requireFailure(build.assemble(), AssetCatalogAssemblyError::LocationEscapesCatalog);
}

TEST_CASE("Assembly fails with UnknownClosureScene for a closure GUID that is not a scene record",
          "[asset_system][asset_catalog]") {
  TempDirGuard dir("closure_unknown");
  Build build(dir.path);
  const AssetCatalogSource source = catalogSourceOf(build.sourceEntries);
  const std::string out = (dir.path / "closure.catalog.txt").string();
  requireFailure(build.assemble(source, {AssetCatalogClosureRequest{guidOf("absent"), out}}),
                 AssetCatalogAssemblyError::UnknownClosureScene);
  requireFailure(build.assemble(source, {AssetCatalogClosureRequest{build.byKey("mat").guid, out}}),
                 AssetCatalogAssemblyError::UnknownClosureScene);
}

// ---------------------------------------------------------------------------
// Plan 0047 M5 (P14): the Runtime's read side -- AssetCatalog / loadAssetCatalog.
// ---------------------------------------------------------------------------

namespace {

[[nodiscard]] fs::path writeAssembledCatalog(Build& build) {
  const auto result = build.assemble();
  REQUIRE(result.isOk());
  const fs::path path = build.dir / "asset_catalog.txt";
  writeText(path, result.value().catalogText);
  return path;
}

[[nodiscard]] std::string catalogTextOf(std::vector<AssetCatalogRecord> records) {
  return serializeAssetCatalog(std::move(records));
}

[[nodiscard]] AssetCatalogRecord relativeRecord(const std::string& key, CatalogAssetType type = CatalogAssetType::Mesh) {
  AssetCatalogRecord record;
  record.guid = guidOf(key);
  record.assetId = assetKey(record.guid);
  record.type = type;
  record.source = CatalogSourceId{CatalogRoot::Assets, key, ""};
  record.artifact = key + ".bin";
  record.metadata = key + ".meta.txt";
  record.artifactSchema = 4;
  record.tool = "test/1";
  return record;
}

void requireCatalogError(const atlantis::Result<AssetCatalog, AssetCatalogError>& result, AssetCatalogError expected) {
  REQUIRE(result.isErr());
  CHECK(toString(result.error()) == toString(expected));
}

}  // namespace

TEST_CASE("loadAssetCatalog reads an assembled catalog: records are found by key and by GUID with locations resolved",
          "[asset_system][asset_catalog][runtime_read]") {
  TempDirGuard dir("load_assembled");
  Build build(dir.path);
  const fs::path path = writeAssembledCatalog(build);

  const auto loaded = loadAssetCatalog(path.string());
  REQUIRE(loaded.isOk());
  const AssetCatalog& catalog = loaded.value();
  CHECK(catalog.size() == 4);
  for (const AssetCatalogRecord& original : build.records) {
    const AssetCatalogRecord* byGuid = catalog.find(original.guid);
    const AssetCatalogRecord* byId = catalog.find(original.assetId);
    REQUIRE(byGuid != nullptr);
    CHECK(byGuid == byId);
    CHECK(byGuid->type == original.type);
    std::vector<AssetGuid> sortedDependencies = original.dependencies;  // a catalog stores them sorted
    std::sort(sortedDependencies.begin(), sortedDependencies.end());
    CHECK(byGuid->dependencies == sortedDependencies);
    // The catalog stores locations relative to its directory; the loaded
    // record carries them resolved against it.
    CHECK(fs::path(byGuid->artifact) == fs::path(original.artifact).lexically_normal());
    CHECK(fs::path(byGuid->metadata) == fs::path(original.metadata).lexically_normal());
  }
  CHECK(catalog.find(guidOf("not-in-the-catalog")) == nullptr);
  CHECK(catalog.find(assetKey(guidOf("not-in-the-catalog"))) == nullptr);

  // Records are held in AssetId order.
  const auto records = catalog.records();
  CHECK(std::is_sorted(records.begin(), records.end(),
                       [](const AssetCatalogRecord& l, const AssetCatalogRecord& r) { return l.assetId < r.assetId; }));
}

TEST_CASE("loadAssetCatalog fails with Unreadable for a missing file", "[asset_system][asset_catalog][runtime_read]") {
  TempDirGuard dir("load_unreadable");
  requireCatalogError(loadAssetCatalog((dir.path / "missing.txt").string()), AssetCatalogError::Unreadable);
}

TEST_CASE("parseAssetCatalog fails with Unparseable for text that is not a catalog",
          "[asset_system][asset_catalog][runtime_read]") {
  requireCatalogError(parseAssetCatalog("not a catalog\n", "dir"), AssetCatalogError::Unparseable);
  requireCatalogError(parseAssetCatalog("atlantis_asset_catalog_version: 1\nrecord_count: 2\n", "dir"),
                      AssetCatalogError::Unparseable);
}

TEST_CASE("parseAssetCatalog fails with LocationNotRelative for an absolute or escaping location",
          "[asset_system][asset_catalog][runtime_read]") {
  AssetCatalogRecord absolute = relativeRecord("a");
  absolute.artifact = (fs::temp_directory_path() / "a.bin").generic_string();
  requireCatalogError(parseAssetCatalog(catalogTextOf({absolute}), "dir"), AssetCatalogError::LocationNotRelative);

  AssetCatalogRecord escaping = relativeRecord("b");
  escaping.metadata = "../b.meta.txt";
  requireCatalogError(parseAssetCatalog(catalogTextOf({escaping}), "dir"), AssetCatalogError::LocationNotRelative);
}

TEST_CASE("parseAssetCatalog fails with DuplicateGuid for two records of one GUID",
          "[asset_system][asset_catalog][runtime_read]") {
  AssetCatalogRecord first = relativeRecord("a");
  AssetCatalogRecord second = relativeRecord("a");
  second.artifact = "other.bin";
  requireCatalogError(parseAssetCatalog(catalogTextOf({first, second}), "dir"), AssetCatalogError::DuplicateGuid);
}

TEST_CASE("parseAssetCatalog fails with AssetIdMismatch when asset_id is not the GUID's key",
          "[asset_system][asset_catalog][runtime_read]") {
  AssetCatalogRecord record = relativeRecord("a");
  record.assetId ^= 1;
  requireCatalogError(parseAssetCatalog(catalogTextOf({record}), "dir"), AssetCatalogError::AssetIdMismatch);
}

TEST_CASE("A camera LUT survives assembly in each supported scene schema", "[asset_system][asset_catalog][camera_lut]") {
  const TempDirGuard dir("camera_lut");
  Build build(dir.path);
  addTable(build, "look.cube");
  auto& scene = build.byKey("scene");
  const auto table = guidOf("look.cube");
  scene.dependencies = {table};
  const std::string reference = " look_lut=" + toString(table) + " 0";
  SECTION("LUT only") { cookCamera(scene, reference); }
  SECTION("with depth of field") { cookCamera(scene, reference, true); }
  SECTION("Black, no lens or width") { cookCamera(scene, reference, false, false, true); }
  SECTION("PCF, no lens or width") { cookCamera(scene, reference, false, false, false, true); }
  SECTION("PCF with Black, depth of field and width") { cookCamera(scene, reference, true, true, true, true); }
  SECTION("Black with depth of field and shadow coverage") { cookCamera(scene, reference, true, true, true); }
  SECTION("with depth of field and shadow coverage") { cookCamera(scene, reference, true, true); }
  REQUIRE(build.assemble().isOk());
}

TEST_CASE("A scene texture edge requires a matching cooked camera and LUT", "[asset_system][asset_catalog][camera_lut]") {
  const TempDirGuard dir("invalid_camera_lut");
  Build build(dir.path);
  addTable(build, "look.cube");
  auto& scene = build.byKey("scene");
  auto& table = build.byKey("look.cube");
  scene.dependencies = {table.guid};
  cookCamera(scene, " look_lut=" + toString(table.guid) + " 1");

  SECTION("another LUT is referenced") { cookCamera(scene, " look_lut=" + toString(guidOf("other.cube")) + " 1"); }
  SECTION("LUT settings without an asset") { cookCamera(scene, " look_lut=none 1"); }
  SECTION("no reference in a later scene schema") { cookCamera(scene, "", true); }
  SECTION("unsupported source and artifact pair") { scene.sourceSchema = kSceneDepthOfFieldSourceVersion; }
  SECTION("supported pair disagrees with the payload") {
    scene.sourceSchema = kSceneDepthOfFieldSourceVersion;
    scene.artifactSchema = kSceneDepthOfFieldArtifactSchemaVersion;
  }
  SECTION("texture has a source schema") { table.sourceSchema = 1; }
  SECTION("texture record has a different schema") { table.artifactSchema = 1; }
  SECTION("derived texture") { table.source.subKey = "image"; }
  SECTION("wrong registered type") { build.sourceEntries.back().type = CatalogAssetType::Mesh; }
  SECTION("wrong registered GUID") { build.sourceEntries.back().guid = guidOf("other.cube"); }
  SECTION("wrong registered path") { build.sourceEntries.back().path = "unrelated.cube"; }
  SECTION("wrong registered root") { build.sourceEntries.back().root = CatalogRoot::Content; }
  SECTION("non-cube source") {
    table.source.path = build.sourceEntries.back().path = build.declarations.back().path = "ordinary.png";
  }
  SECTION("ordinary RGBA payload with a LUT record") {
    const std::uint8_t pixel[] = {0, 0, 0, 255};
    REQUIRE(cookTexture(pixel, 1, 1, 4, TextureColorSpace::Unorm, table.source.path, table.guid,
                        table.artifact, table.metadata).isOk());
  }
  SECTION("corrupt scene") { writeText(scene.artifact, "short"); }
  SECTION("corrupt table") { writeText(table.artifact, "short"); }

  const auto result = build.assemble();
  requireFailure(result, AssetCatalogAssemblyError::DependencyTypeMismatch);
  CHECK(result.error().subject == toString(scene.guid) + " -> " + toString(table.guid));
}

TEST_CASE("Shared LUT validation never substitutes for camera ownership", "[asset_system][asset_catalog][camera_lut]") {
  const TempDirGuard dir("shared_camera_lut");
  Build build(dir.path);
  addTable(build, "look.cube");
  const auto table = guidOf("look.cube");
  build.records.push_back(makeRecord(dir.path, CatalogAssetType::Scene, "second", {table}));
  build.sourceEntries.push_back({guidOf("second"), CatalogAssetType::Scene, CatalogRoot::Assets, "second"});
  build.declarations.push_back({CatalogAssetType::Scene, CatalogRoot::Assets, "second"});
  auto& first = build.byKey("scene");
  auto& second = build.byKey("second");
  first.dependencies = {table};
  const std::string reference = " look_lut=" + toString(table) + " 1";
  cookCamera(first, reference);
  cookCamera(second, reference);
  REQUIRE(build.assemble().isOk());

  auto& later = first.guid < second.guid ? second : first;
  cookCamera(later, "", true);
  const auto result = build.assemble();
  requireFailure(result, AssetCatalogAssemblyError::DependencyTypeMismatch);
  CHECK(result.error().subject == toString(later.guid) + " -> " + toString(table));

  writeText(build.byKey("look.cube").metadata, sidecarText(CatalogAssetType::Texture, guidOf("wrong")));
  requireFailure(build.assemble(), AssetCatalogAssemblyError::SidecarGuidMismatch);
}

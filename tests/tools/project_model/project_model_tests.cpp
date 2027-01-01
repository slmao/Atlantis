#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/tools/project_model/project_diagnostics.h>
#include <atlantis/tools/project_model/project_manifest.h>
#include <atlantis/tools/project_model/sdk_manifest.h>
#include <atlantis/tools/project_model/semver.h>

#include <catch2/catch_test_macros.hpp>

#include <chrono>
#include <cstdlib>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <string>

using namespace atlantis::tools::project_model;

namespace {

std::filesystem::path makeTempDir(const std::string& tag) {
  const auto stamp = std::chrono::steady_clock::now().time_since_epoch().count();
  const auto dir = std::filesystem::temp_directory_path() / ("atlantis_0203_" + tag + "_" + std::to_string(stamp));
  std::filesystem::create_directories(dir);
  return dir;
}

void writeText(const std::filesystem::path& path, const std::string& content) {
  std::filesystem::create_directories(path.parent_path());
  std::ofstream out(path, std::ios::binary);
  REQUIRE(out.good());
  out << content;
}

constexpr const char* kValidProjectJson = R"({
  "schemaVersion": 1,
  "name": "RuinsAdventure",
  "engineVersion": "0.1.0",
  "entryScene": "assets/scenes/main.scene.txt",
  "entrySceneGuid": "11111111-2222-4333-8444-555555555555",
  "assetsRoot": "assets",
  "catalogSource": "assets/asset_catalog.txt",
  "cookedDir": ".atlantis/cooked",
  "gameplay": {
    "launcherProject": "src/Launcher/Launcher.csproj",
    "logicProject": "src/GameLogic/GameLogic.csproj",
    "logicAssembly": "GameLogic"
  }
})";

constexpr const char* kValidSdkJson = R"({
  "schemaVersion": 1,
  "engineVersion": "0.1.0",
  "gitCommit": "abc1234",
  "platform": "win-x64",
  "configuration": "Debug",
  "dotnetSdk": "10.0.111",
  "shaderManifest": "shaders/shader_manifest.json",
  "tools": {
    "runtime": "bin/atlantis_runtime.exe",
    "cli": "bin/atlantis.exe",
    "assetCooker": "bin/atlantis_asset_cooker.exe",
    "gltfImporter": "bin/atlantis_gltf_importer.exe",
    "doctor": "bin/atlantis_doctor.exe",
    "editor": null
  },
  "assets": {
    "minimalCube": "assets/minimal_cube.amesh",
    "minimalCubeMeta": "assets/minimal_cube.amesh.meta",
    "defaultEnvironment": "assets/default_environment.aenv",
    "defaultEnvironmentMeta": "assets/default_environment.aenv.meta"
  },
  "managedAssemblies": {
    "gameplay": "sdk/dotnet/Atlantis.Gameplay.dll",
    "msbuildProps": "sdk/dotnet/Atlantis.Sdk.props"
  },
  "templates": {
    "blankCsharp": "templates/blank_csharp"
  }
})";

}  // namespace

TEST_CASE("SemVer parsing and compatibility matrix", "[project_model]") {
  const auto v010 = parseSemVer("0.1.0");
  REQUIRE(v010.has_value());
  CHECK(*v010 == SemVer{0, 1, 0});
  CHECK(toString(*v010) == "0.1.0");

  CHECK_FALSE(parseSemVer("1.2").has_value());
  CHECK_FALSE(parseSemVer("01.2.3").has_value());
  CHECK_FALSE(parseSemVer("1.2.3-rc1").has_value());
  CHECK_FALSE(parseSemVer("1.2.3.4").has_value());

  CHECK(isEngineVersionCompatible(SemVer{0, 1, 0}, SemVer{0, 1, 0}));
  CHECK(isEngineVersionCompatible(SemVer{0, 2, 0}, SemVer{0, 1, 5}));
  CHECK(isEngineVersionCompatible(SemVer{0, 1, 2}, SemVer{0, 1, 1}));
  CHECK_FALSE(isEngineVersionCompatible(SemVer{0, 1, 0}, SemVer{0, 1, 1}));
  CHECK_FALSE(isEngineVersionCompatible(SemVer{1, 0, 0}, SemVer{0, 1, 0}));
  CHECK_FALSE(isEngineVersionCompatible(SemVer{0, 1, 0}, SemVer{1, 0, 0}));
}

TEST_CASE("Safe relative path rejects traversal, absolute, and Windows separators", "[project_model]") {
  CHECK(isSafeRelativePath("assets/scenes/main.scene.txt"));
  CHECK(isSafeRelativePath(".atlantis/cooked"));
  CHECK_FALSE(isSafeRelativePath(""));
  CHECK_FALSE(isSafeRelativePath("/abs/path"));
  CHECK_FALSE(isSafeRelativePath("C:/win/path"));
  CHECK_FALSE(isSafeRelativePath("assets\\scenes\\main.scene.txt"));
  CHECK_FALSE(isSafeRelativePath("../escape"));
  CHECK_FALSE(isSafeRelativePath("assets/../escape"));
  CHECK_FALSE(isSafeRelativePath("./dot"));
  CHECK_FALSE(isSafeRelativePath("assets/"));
}

TEST_CASE("ProjectManifest parses valid v1 JSON and rejects invalid schemas", "[project_model]") {
  auto ok = parseProjectManifest(kValidProjectJson);
  REQUIRE(ok.isOk());
  CHECK(ok.value().name == "RuinsAdventure");
  CHECK(ok.value().engineVersion == SemVer{0, 1, 0});
  CHECK(ok.value().gameplay.logicAssembly == "GameLogic");

  auto badVersion = parseProjectManifest(R"({"schemaVersion": 2})");
  REQUIRE(badVersion.isErr());
  CHECK(badVersion.error().code == ProjectManifestErrorCode::UnsupportedSchemaVersion);

  auto traversal = parseProjectManifest(R"({
    "schemaVersion": 1, "name": "Bad", "engineVersion": "0.1.0",
    "entryScene": "../outside.scene.txt",
    "entrySceneGuid": "11111111-2222-4333-8444-555555555555",
    "assetsRoot": "assets", "catalogSource": "assets/asset_catalog.txt",
    "cookedDir": ".atlantis/cooked",
    "gameplay": {"launcherProject": "a.csproj", "logicProject": "b.csproj", "logicAssembly": "B"}
  })");
  REQUIRE(traversal.isErr());
  CHECK(traversal.error().code == ProjectManifestErrorCode::InvalidRelativePath);

  auto nilGuid = parseProjectManifest(R"({
    "schemaVersion": 1, "name": "Bad", "engineVersion": "0.1.0",
    "entryScene": "assets/scenes/main.scene.txt",
    "entrySceneGuid": "00000000-0000-0000-0000-000000000000",
    "assetsRoot": "assets", "catalogSource": "assets/asset_catalog.txt",
    "cookedDir": ".atlantis/cooked",
    "gameplay": {"launcherProject": "a.csproj", "logicProject": "b.csproj", "logicAssembly": "B"}
  })");
  REQUIRE(nilGuid.isErr());
  CHECK(nilGuid.error().code == ProjectManifestErrorCode::InvalidGuid);
}

TEST_CASE("ProjectManifest on-disk validation checks files, catalog GUID, and SDK SemVer lock", "[project_model]") {
  const auto root = makeTempDir("proj");
  const auto cleanup = [&]() { std::error_code ec; std::filesystem::remove_all(root, ec); };

  writeText(root / "assets/scenes/main.scene.txt", "atlantis_scene_source_version: 7\nnode_count: 0\n");
  writeText(root / "assets/asset_catalog.txt",
            "atlantis_asset_catalog_source_version: 1\nentry_count: 1\n"
            "asset: guid=11111111-2222-4333-8444-555555555555 type=scene root=assets path=scenes/main.scene.txt\n");
  writeText(root / "src/Launcher/Launcher.csproj", "<Project/>");
  writeText(root / "src/GameLogic/GameLogic.csproj", "<Project/>");

  auto proj = parseProjectManifest(kValidProjectJson);
  REQUIRE(proj.isOk());
  auto sdk = parseSdkManifest(kValidSdkJson);
  REQUIRE(sdk.isOk());

  CHECK(validateProjectOnDisk(root, proj.value(), &sdk.value()).isOk());

  // Older SDK must fail SemVer lock.
  SdkManifest olderSdk = sdk.value();
  olderSdk.engineVersion = SemVer{0, 0, 9};
  auto incompat = validateProjectOnDisk(root, proj.value(), &olderSdk);
  REQUIRE(incompat.isErr());
  CHECK(incompat.error().code == ProjectManifestErrorCode::VersionIncompatible);

  // Catalog GUID mismatch must fail cleanly.
  writeText(root / "assets/asset_catalog.txt",
            "atlantis_asset_catalog_source_version: 1\nentry_count: 1\n"
            "asset: guid=aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee type=scene root=assets path=scenes/main.scene.txt\n");
  auto mismatch = validateProjectOnDisk(root, proj.value(), &sdk.value());
  REQUIRE(mismatch.isErr());
  CHECK(mismatch.error().code == ProjectManifestErrorCode::EntrySceneGuidMismatch);

  cleanup();
}

TEST_CASE("SdkManifest validates staged artifacts and shader_manifest.json completeness", "[project_model]") {
  const auto sdkRoot = makeTempDir("sdk");
  const auto cleanup = [&]() { std::error_code ec; std::filesystem::remove_all(sdkRoot, ec); };

  auto sdk = parseSdkManifest(kValidSdkJson);
  REQUIRE(sdk.isOk());

  writeText(sdkRoot / "bin/atlantis_runtime.exe", "stub");
  writeText(sdkRoot / "bin/atlantis.exe", "stub");
  writeText(sdkRoot / "bin/atlantis_asset_cooker.exe", "stub");
  writeText(sdkRoot / "bin/atlantis_gltf_importer.exe", "stub");
  writeText(sdkRoot / "bin/atlantis_doctor.exe", "stub");
  writeText(sdkRoot / "assets/minimal_cube.amesh", "stub");
  writeText(sdkRoot / "assets/minimal_cube.amesh.meta", "stub");
  writeText(sdkRoot / "assets/default_environment.aenv", "stub");
  writeText(sdkRoot / "assets/default_environment.aenv.meta", "stub");
  writeText(sdkRoot / "sdk/dotnet/Atlantis.Gameplay.dll", "stub");
  writeText(sdkRoot / "sdk/dotnet/Atlantis.Sdk.props", "<Project/>");
  std::filesystem::create_directories(sdkRoot / "templates/blank_csharp");
  writeText(sdkRoot / "shaders/shader_manifest.json", R"({
    "schemaVersion": 1,
    "entries": [{
      "id": "minimal_mesh",
      "vertexSpirv": "a.vert.spv",
      "vertexReflection": "a.vert.reflect.json",
      "fragmentSpirv": "a.frag.spv",
      "fragmentReflection": "a.frag.reflect.json",
      "groups": ["core"]
    }]
  })");
  writeText(sdkRoot / "shaders/a.vert.spv", "spv");
  writeText(sdkRoot / "shaders/a.vert.reflect.json", "{}");
  writeText(sdkRoot / "shaders/a.frag.spv", "spv");
  writeText(sdkRoot / "shaders/a.frag.reflect.json", "{}");

  auto ok = validateSdkOnDisk(sdkRoot, sdk.value());
  REQUIRE(ok.isOk());
  CHECK(ok.value() == 1u);

  std::filesystem::remove(sdkRoot / "shaders/a.frag.spv");
  auto missing = validateSdkOnDisk(sdkRoot, sdk.value());
  REQUIRE(missing.isErr());
  CHECK(missing.error().code == SdkManifestErrorCode::MissingFile);

  // Spec 0235 R4: optional android block in sdk_manifest.json parses and validates on disk.
  std::string androidSdkJson = std::string(kValidSdkJson);
  const std::size_t closePos = androidSdkJson.rfind('}');
  REQUIRE(closePos != std::string::npos);
  androidSdkJson.insert(closePos,
                        R"(, "android": {
    "runtimeCapiArm64": "android/arm64-v8a/libatlantis_runtime_capi.so",
    "validationLayerArm64": null,
    "hostActivitySource": "sdk/android/AtlantisGameActivity.cs"
  })");
  auto androidSdk = parseSdkManifest(androidSdkJson);
  REQUIRE(androidSdk.isOk());
  REQUIRE(androidSdk.value().android.has_value());
  CHECK(androidSdk.value().android->runtimeCapiArm64 == "android/arm64-v8a/libatlantis_runtime_capi.so");
  CHECK_FALSE(androidSdk.value().android->validationLayerArm64.has_value());
  CHECK(androidSdk.value().android->hostActivitySource == "sdk/android/AtlantisGameActivity.cs");
  writeText(sdkRoot / "shaders/a.frag.spv", "spv");
  CHECK(validateSdkOnDisk(sdkRoot, androidSdk.value()).isErr());
  writeText(sdkRoot / "android/arm64-v8a/libatlantis_runtime_capi.so", "elf");
  writeText(sdkRoot / "sdk/android/AtlantisGameActivity.cs", "// host");
  CHECK(validateSdkOnDisk(sdkRoot, androidSdk.value()).isOk());

  cleanup();
}

TEST_CASE("analyzeProjectReferences detects deleted assets, broken references, and glTF transitive deletion impact",
          "[project_model][diagnostics]") {
  const auto root = makeTempDir("diagnostics");
  const auto cleanup = [&] {
    std::error_code ec;
    std::filesystem::remove_all(root, ec);
  };

  const std::string sceneGuid = "20900000-0000-4000-8000-000000000001";
  const std::string meshGuid = "20900000-0000-4000-8000-000000000002";
  const std::string matGuid = "20900000-0000-4000-8000-000000000003";
  const std::string texGuid = "20900000-0000-4000-8000-000000000004";
  const std::string gltfRootGuid = "20900000-0000-4000-8000-000000000005";
  const std::string gltfChildMeshGuid = "20900000-0000-4000-8000-000000000055";

  writeText(root / "atlantis.project.json", R"({
    "schemaVersion": 1,
    "name": "DiagDemo",
    "engineVersion": "0.1.0",
    "entryScene": "assets/scenes/main.scene.txt",
    "entrySceneGuid": ")" + sceneGuid + R"(",
    "assetsRoot": "assets",
    "catalogSource": "assets/asset_catalog.txt",
    "cookedDir": ".atlantis/cooked",
    "gameplay": {
      "launcherProject": "src/Launcher/Launcher.csproj",
      "logicProject": "src/GameLogic/GameLogic.csproj",
      "logicAssembly": "GameLogic"
    }
  })");
  writeText(root / "assets/asset_catalog.txt",
            "atlantis_asset_catalog_source_version: 1\n"
            "entry_count: 5\n"
            "asset: guid=" + matGuid + " type=material root=assets path=materials/stone.material.txt\n"
            "asset: guid=" + meshGuid + " type=mesh root=assets path=meshes/cube.mesh.txt\n"
            "asset: guid=" + sceneGuid + " type=scene root=assets path=scenes/main.scene.txt\n"
            "asset: guid=" + texGuid + " type=texture root=assets path=textures/stone.png\n"
            "asset: guid=" + gltfRootGuid + " type=gltf_import root=content path=ruin/pillar.gltf\n");
  writeText(root / "assets/meshes/cube.mesh.txt", "stub");
  writeText(root / "assets/textures/stone.png", "stub");
  writeText(root / "content/ruin/pillar.gltf", "{}");
  writeText(root / "assets/materials/stone.material.txt",
            "atlantis_material_source_version: 10\n"
            "kind: unlit_textured\n"
            "texture: " + texGuid + "\n"
            "filter: linear\n"
            "address_mode: repeat\n");
  writeText(root / "assets/scenes/main.scene.txt",
            "atlantis_scene_source_version: 7\n"
            "node_count: 2\n"
            "active_camera: none\n"
            "node: node_id=1 guid=20900000-0000-4000-8000-000000000101 parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=" +
                meshGuid + " material=" + matGuid + "\n"
            "node: node_id=2 guid=20900000-0000-4000-8000-000000000102 parent=none position=2.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=" +
                gltfChildMeshGuid + "\n");
  atlantis::asset_system::AssetCatalogRecord gltfChildRec{};
  gltfChildRec.guid = atlantis::asset_system::parseAssetGuid(gltfChildMeshGuid).value();
  gltfChildRec.assetId = atlantis::asset_system::assetKey(gltfChildRec.guid);
  gltfChildRec.type = atlantis::asset_system::CatalogAssetType::Mesh;
  gltfChildRec.source = {atlantis::asset_system::CatalogRoot::Content, "ruin/pillar.gltf", "mesh/0"};
  gltfChildRec.artifact = "imports/ruin/pillar.amesh";
  gltfChildRec.metadata = "imports/ruin/pillar.amesh.meta";
  gltfChildRec.artifactSchema = 5;
  gltfChildRec.tool = "atlantis_gltf_importer";
  writeText(root / ".atlantis/cooked/asset_catalog.txt",
            atlantis::asset_system::serializeAssetCatalog({gltfChildRec}));

  auto manifest = loadProjectManifest(root / "atlantis.project.json");
  REQUIRE(manifest.isOk());

  // Spec 0218 R2/R5: extract authoritative per-scene entity GUIDs and initial transforms offline.
  auto sceneIdx = collectProjectSceneEntityIndices(root, manifest.value());
  REQUIRE(sceneIdx.isOk());
  REQUIRE(sceneIdx.value().size() == 1u);
  CHECK(atlantis::asset_system::toString(sceneIdx.value()[0].sceneGuid) == sceneGuid);
  REQUIRE(sceneIdx.value()[0].entities.size() == 2u);
  CHECK(atlantis::asset_system::toString(sceneIdx.value()[0].entities[1].guid) ==
        "20900000-0000-4000-8000-000000000102");
  CHECK(sceneIdx.value()[0].entities[1].position[0] == 2.0f);
  const std::string idxJson = serializeSceneEntityIndexJson(sceneIdx.value());
  CHECK(idxJson.find("20900000-0000-4000-8000-000000000102") != std::string::npos);

  auto report = analyzeProjectReferences(root, manifest.value());
  REQUIRE(report.isOk());
  const std::string withCompDiag = serializeDiagnosticsJson(
      report.value(), std::nullopt, nullptr, false,
      R"([{"code":"GSC005","message":"bad field"}])", std::nullopt);
  CHECK(withCompDiag.find("\"ok\":false") != std::string::npos);
  CHECK(withCompDiag.find("\"componentDiagnostics\":[{\"code\":\"GSC005\"") != std::string::npos);

  // 1. Healthy project + transitive glTF deletion-impact query.
  auto okRep = analyzeProjectReferences(root, manifest.value());
  REQUIRE(okRep.isOk());
  CHECK(okRep.value().healthy());
  CHECK(okRep.value().missingSources.empty());
  CHECK(okRep.value().brokenReferences.empty());

  auto impactByRoot = queryDeletionImpact(okRep.value(), gltfRootGuid);
  REQUIRE(impactByRoot.size() == 1);
  CHECK(impactByRoot[0].nodeId == 2u);
  CHECK(impactByRoot[0].nodeGuid == "20900000-0000-4000-8000-000000000102");
  CHECK(impactByRoot[0].field == "mesh");

  auto impactByPath = queryDeletionImpact(okRep.value(), "content/ruin/pillar.gltf");
  REQUIRE(impactByPath.size() == 1);
  CHECK(impactByPath[0].nodeId == 2u);

  const std::string json = serializeDiagnosticsJson(okRep.value(), "content/ruin/pillar.gltf", &impactByPath);
  CHECK(json.find("\"schema\":\"atlantis.project_diagnostics/1\"") != std::string::npos);
  CHECK(json.find("\"ok\":true") != std::string::npos);
  CHECK(json.find("\"nodeId\":2") != std::string::npos);

  // 2. Deleting both a direct mesh and the glTF source pinpoints both impacted scene nodes.
  std::filesystem::remove(root / "assets/meshes/cube.mesh.txt");
  std::filesystem::remove(root / "content/ruin/pillar.gltf");
  auto deletedRep = analyzeProjectReferences(root, manifest.value());
  REQUIRE(deletedRep.isOk());
  CHECK_FALSE(deletedRep.value().healthy());
  CHECK(deletedRep.value().missingSources.size() == 2);
  REQUIRE(deletedRep.value().brokenReferences.size() == 2);
  CHECK(deletedRep.value().brokenReferences[0].nodeId == 1u);
  CHECK(deletedRep.value().brokenReferences[0].reason == BrokenRefReason::SourceDeleted);
  CHECK(deletedRep.value().brokenReferences[1].nodeId == 2u);
  CHECK(deletedRep.value().brokenReferences[1].reason == BrokenRefReason::SourceDeleted);

  // 3. Removing texture from catalog pinpoints broken material texture reference.
  writeText(root / "assets/asset_catalog.txt",
            "atlantis_asset_catalog_source_version: 1\n"
            "entry_count: 4\n"
            "asset: guid=" + matGuid + " type=material root=assets path=materials/stone.material.txt\n"
            "asset: guid=" + meshGuid + " type=mesh root=assets path=meshes/cube.mesh.txt\n"
            "asset: guid=" + sceneGuid + " type=scene root=assets path=scenes/main.scene.txt\n"
            "asset: guid=" + gltfRootGuid + " type=gltf_import root=content path=ruin/pillar.gltf\n");
  auto missingTexRep = analyzeProjectReferences(root, manifest.value());
  REQUIRE(missingTexRep.isOk());
  bool foundMatTexBroken = false;
  for (const auto& b : missingTexRep.value().brokenReferences) {
    if (b.ownerKind == "material" && b.field == "texture" && b.reason == BrokenRefReason::MissingFromCatalog) {
      foundMatTexBroken = true;
    }
  }
  CHECK(foundMatTexBroken);

  cleanup();
}

TEST_CASE("atlantis_project_model library respects module boundaries", "[project_model][boundary]") {
  const std::filesystem::path srcDir(ATLANTIS_PROJECT_MODEL_SOURCE_DIR);
  const char* forbidden[] = {
      "atlantis/rhi/", "atlantis/renderer/", "atlantis/vulkan_backend/",
      "atlantis/platform/", "atlantis/world/", "atlantis/runtime/", "vulkan/",
  };
  for (const auto& entry : std::filesystem::recursive_directory_iterator(srcDir)) {
    if (!entry.is_regular_file()) continue;
    if (entry.path().filename() == "doctor_main.cpp") continue;
    const auto ext = entry.path().extension().string();
    if (ext != ".h" && ext != ".cpp") continue;
    std::ifstream in(entry.path());
    std::ostringstream ss;
    ss << in.rdbuf();
    const std::string text = ss.str();
    for (const char* banned : forbidden) {
      INFO("File: " << entry.path().generic_string() << " banned include: " << banned);
      CHECK(text.find(banned) == std::string::npos);
    }
  }
}

#ifdef _WIN32
TEST_CASE("atlantis_doctor reports usage error (exit 2), missing SDK (exit 1), and runtime_capi ABI probe",
          "[project_model][tool]") {
  const std::string exe = std::string("\"") + ATLANTIS_DOCTOR_EXECUTABLE + "\"";
  const auto runCapture = [&](const std::string& args, const std::filesystem::path& outFile, std::string& captured) {
    const std::string cmd = "\"" + exe + " " + args + " >\"" + outFile.string() + "\" 2>nul\"";
    const int rc = std::system(cmd.c_str());
    std::ifstream in(outFile);
    std::ostringstream ss;
    ss << in.rdbuf();
    captured = ss.str();
    return rc;
  };

  const int usageRc = std::system(("\"" + exe + " --unknown-flag >nul 2>nul\"").c_str());
  CHECK(usageRc == 2);

  const auto missingDir = makeTempDir("missing_sdk");
  std::string missingJson;
  const int failRc = runCapture("--sdk \"" + missingDir.string() + "\" --json", missingDir / "doctor_missing.json", missingJson);
  CHECK(failRc == 1);
  CHECK(missingJson.find("\"name\":\"runtime_capi\",\"passed\":false") != std::string::npos);

  // Corrupt stub DLL must report runtime_capi load failure cleanly.
  const auto stubSdk = makeTempDir("stub_capi_sdk");
  writeText(stubSdk / "bin/atlantis_runtime_capi.dll", "not-a-valid-pe-dll");
  std::string stubJson;
  const int stubRc = runCapture("--sdk \"" + stubSdk.string() + "\" --json", stubSdk / "doctor_stub.json", stubJson);
  CHECK(stubRc == 1);
  CHECK(stubJson.find("\"name\":\"runtime_capi\",\"passed\":false") != std::string::npos);
  CHECK(stubJson.find("failed to load bin/atlantis_runtime_capi.dll") != std::string::npos);

  // Live built atlantis_runtime_capi.dll must pass the runtime_capi ABI >= 1.7.0 probe (Spec 0233 R2).
  std::error_code ec;
  const std::filesystem::path doctorPath(ATLANTIS_DOCTOR_EXECUTABLE);
  const std::filesystem::path configName = doctorPath.parent_path().filename();
  const std::filesystem::path builtCapi =
      doctorPath.parent_path().parent_path().parent_path().parent_path() / "runtime" / "capi" / configName /
      "atlantis_runtime_capi.dll";
  if (std::filesystem::is_regular_file(builtCapi, ec)) {
    const auto liveSdk = makeTempDir("live_capi_sdk");
    std::filesystem::create_directories(liveSdk / "bin", ec);
    std::filesystem::copy_file(builtCapi, liveSdk / "bin/atlantis_runtime_capi.dll",
                               std::filesystem::copy_options::overwrite_existing, ec);
    REQUIRE_FALSE(ec);
    std::string liveJson;
    (void)runCapture("--sdk \"" + liveSdk.string() + "\" --json", liveSdk / "doctor_live.json", liveJson);
    CHECK(liveJson.find("\"name\":\"runtime_capi\",\"passed\":true,\"detail\":\"atlantis_runtime_capi 1.46.") !=
          std::string::npos);
    std::string androidJson;
    (void)runCapture("--sdk \"" + liveSdk.string() + "\" --android --json", liveSdk / "doctor_android.json", androidJson);
    CHECK(androidJson.find("\"name\":\"android_sdk\"") != std::string::npos);
    CHECK(androidJson.find("\"name\":\"android_ndk\"") != std::string::npos);
    CHECK(androidJson.find("\"name\":\"dotnet_android\"") != std::string::npos);
    CHECK(androidJson.find("\"name\":\"android_runtime_capi\",\"passed\":false") != std::string::npos);
    std::filesystem::remove_all(liveSdk, ec);
  }

  std::filesystem::remove_all(missingDir, ec);
  std::filesystem::remove_all(stubSdk, ec);
}
#endif

TEST_CASE("sdk_manifest parses optional tools.uiTool cleanly (Spec 0245 R3)", "[project_model]") {
  const std::string json = R"({
    "schemaVersion": 1,
    "engineVersion": "0.1.0",
    "gitCommit": "abc1234",
    "platform": "win-x64",
    "configuration": "Debug",
    "dotnetSdk": "10.0.100",
    "shaderManifest": "shaders/shader_manifest.json",
    "tools": {
      "runtime": "bin/atlantis_runtime.exe",
      "cli": "bin/atlantis.exe",
      "assetCooker": "bin/atlantis_asset_cooker.exe",
      "gltfImporter": "bin/atlantis_gltf_importer.exe",
      "doctor": "bin/atlantis_doctor.exe",
      "uiTool": "sdk/dotnet/ui_tool/Atlantis.Ui.Cli.dll"
    },
    "assets": {
      "minimalCube": "assets/minimal_cube.amesh",
      "minimalCubeMeta": "assets/minimal_cube.amesh.meta",
      "defaultEnvironment": "assets/default_environment.aenv",
      "defaultEnvironmentMeta": "assets/default_environment.aenv.meta"
    },
    "managedAssemblies": {
      "gameplay": "sdk/dotnet/Atlantis.Gameplay.dll",
      "msbuildProps": "sdk/dotnet/Atlantis.Sdk.props"
    },
    "templates": { "blankCsharp": "templates/blank_csharp" }
  })";
  auto parsed = parseSdkManifest(json);
  REQUIRE(parsed.isOk());
  REQUIRE(parsed.value().tools.uiTool.has_value());
  CHECK(*parsed.value().tools.uiTool == "sdk/dotnet/ui_tool/Atlantis.Ui.Cli.dll");
  CHECK_FALSE(parsed.value().tools.animTool.has_value());
}

TEST_CASE("sdk_manifest parses optional tools.animTool cleanly (Spec 0305 R3)", "[project_model]") {
  const std::string json = R"({
    "schemaVersion": 1,
    "engineVersion": "0.1.0",
    "gitCommit": "abc1234",
    "platform": "win-x64",
    "configuration": "Release",
    "dotnetSdk": "10.0.100",
    "shaderManifest": "shaders/shader_manifest.json",
    "tools": {
      "runtime": "bin/atlantis_runtime.exe",
      "cli": "bin/atlantis.exe",
      "assetCooker": "bin/atlantis_asset_cooker.exe",
      "gltfImporter": "bin/atlantis_gltf_importer.exe",
      "doctor": "bin/atlantis_doctor.exe",
      "uiTool": "sdk/dotnet/ui_tool/Atlantis.Ui.Cli.dll",
      "animTool": "sdk/dotnet/anim_tool/Atlantis.Animation.Cli.dll"
    },
    "assets": {
      "minimalCube": "assets/minimal_cube.amesh",
      "minimalCubeMeta": "assets/minimal_cube.amesh.meta",
      "defaultEnvironment": "assets/default_environment.aenv",
      "defaultEnvironmentMeta": "assets/default_environment.aenv.meta"
    },
    "managedAssemblies": {
      "gameplay": "sdk/dotnet/Atlantis.Gameplay.dll",
      "msbuildProps": "sdk/dotnet/Atlantis.Sdk.props"
    },
    "templates": { "blankCsharp": "templates/blank_csharp" }
  })";
  auto parsed = parseSdkManifest(json);
  REQUIRE(parsed.isOk());
  REQUIRE(parsed.value().tools.animTool.has_value());
  CHECK(*parsed.value().tools.animTool == "sdk/dotnet/anim_tool/Atlantis.Animation.Cli.dll");
  CHECK_FALSE(parsed.value().tools.vfxTool.has_value());
}

TEST_CASE("sdk_manifest parses optional tools.vfxTool cleanly (Spec 0310 R3)", "[project_model]") {
  const std::string json = R"({
    "schemaVersion": 1,
    "engineVersion": "0.1.0",
    "gitCommit": "abc1234",
    "platform": "win-x64",
    "configuration": "Release",
    "dotnetSdk": "10.0.100",
    "shaderManifest": "shaders/shader_manifest.json",
    "tools": {
      "runtime": "bin/atlantis_runtime.exe",
      "cli": "bin/atlantis.exe",
      "assetCooker": "bin/atlantis_asset_cooker.exe",
      "gltfImporter": "bin/atlantis_gltf_importer.exe",
      "doctor": "bin/atlantis_doctor.exe",
      "uiTool": "sdk/dotnet/ui_tool/Atlantis.Ui.Cli.dll",
      "animTool": "sdk/dotnet/anim_tool/Atlantis.Animation.Cli.dll",
      "vfxTool": "sdk/dotnet/vfx_tool/Atlantis.Vfx.Cli.dll"
    },
    "assets": {
      "minimalCube": "assets/minimal_cube.amesh",
      "minimalCubeMeta": "assets/minimal_cube.amesh.meta",
      "defaultEnvironment": "assets/default_environment.aenv",
      "defaultEnvironmentMeta": "assets/default_environment.aenv.meta"
    },
    "managedAssemblies": {
      "gameplay": "sdk/dotnet/Atlantis.Gameplay.dll",
      "msbuildProps": "sdk/dotnet/Atlantis.Sdk.props"
    },
    "templates": { "blankCsharp": "templates/blank_csharp" }
  })";
  auto parsed = parseSdkManifest(json);
  REQUIRE(parsed.isOk());
  REQUIRE(parsed.value().tools.vfxTool.has_value());
  CHECK(*parsed.value().tools.vfxTool == "sdk/dotnet/vfx_tool/Atlantis.Vfx.Cli.dll");
}

TEST_CASE("Spec 0329: ProjectManifest parses optional textureCompression and generateMipmaps with safe defaults",
          "[project_model][spec0329]") {
  const std::string base = R"({
    "schemaVersion": 1,
    "name": "TexDemo",
    "engineVersion": "0.1.0",
    "entryScene": "assets/scenes/main.scene.txt",
    "entrySceneGuid": "00000000-0000-4000-8000-000000000001",
    "assetsRoot": "assets",
    "catalogSource": "assets/asset_catalog.txt",
    "cookedDir": ".atlantis/cooked",
    "gameplay": {
      "launcherProject": "src/Launcher/Launcher.csproj",
      "logicProject": "src/GameLogic/GameLogic.csproj",
      "logicAssembly": "GameLogic"
    }
  })";
  const auto defParsed = parseProjectManifest(base);
  REQUIRE(defParsed.isOk());
  CHECK(defParsed.value().textureCompression == "auto");
  CHECK(defParsed.value().generateMipmaps == true);

  std::string withFields = base;
  withFields.insert(withFields.rfind('}'), R"(, "textureCompression": "astc4x4", "generateMipmaps": false)");
  const auto customParsed = parseProjectManifest(withFields);
  REQUIRE(customParsed.isOk());
  CHECK(customParsed.value().textureCompression == "astc4x4");
  CHECK(customParsed.value().generateMipmaps == false);

  std::string invalid = base;
  invalid.insert(invalid.rfind('}'), R"(, "textureCompression": "etc2")");
  const auto badParsed = parseProjectManifest(invalid);
  REQUIRE(badParsed.isErr());
  CHECK(badParsed.error().code == ProjectManifestErrorCode::InvalidField);
}

TEST_CASE("Spec 0373: ProjectManifest parses and validates optional runtimeData paths safely",
          "[project_model][spec0373]") {
  const std::string base = R"({
    "schemaVersion": 1,
    "name": "BridgeGame",
    "engineVersion": "0.1.0",
    "entryScene": "assets/scenes/main.scene.txt",
    "entrySceneGuid": "00000000-0000-4000-8000-000000000001",
    "assetsRoot": "assets",
    "catalogSource": "assets/asset_catalog.txt",
    "cookedDir": ".atlantis/cooked",
    "gameplay": {
      "launcherProject": "src/Launcher/Launcher.csproj",
      "logicProject": "src/GameLogic/GameLogic.csproj",
      "logicAssembly": "GameLogic"
    }
  })";

  REQUIRE(parseProjectManifest(base).isOk());
  CHECK(parseProjectManifest(base).value().runtimeData.empty());

  std::string withRd = base;
  withRd.insert(withRd.rfind('}'),
                R"(, "runtimeData": ["gameplay/behavior/behavior_ir.json", "gameplay/schedules", "gameplay/schedules"])");
  const auto parsed = parseProjectManifest(withRd);
  REQUIRE(parsed.isOk());
  REQUIRE(parsed.value().runtimeData.size() == 2);
  CHECK(parsed.value().runtimeData[0] == "gameplay/behavior/behavior_ir.json");
  CHECK(parsed.value().runtimeData[1] == "gameplay/schedules");

  std::string traversal = base;
  traversal.insert(traversal.rfind('}'), R"(, "runtimeData": ["../escape.json"])");
  const auto badTrav = parseProjectManifest(traversal);
  REQUIRE(badTrav.isErr());
  CHECK(badTrav.error().code == ProjectManifestErrorCode::InvalidRelativePath);

  std::string badType = base;
  badType.insert(badType.rfind('}'), R"(, "runtimeData": "gameplay/behavior")");
  const auto badArr = parseProjectManifest(badType);
  REQUIRE(badArr.isErr());
  CHECK(badArr.error().code == ProjectManifestErrorCode::InvalidField);

  // validateProjectOnDisk fails closed when a declared runtimeData entry is missing on disk.
  const auto dir = makeTempDir("spec0373_rd");
  writeText(dir / "assets" / "scenes" / "main.scene.txt", "atlantis_scene_source_version: 7\nnode_count: 0\n");
  writeText(dir / "assets" / "asset_catalog.txt",
            "atlantis_asset_catalog_source_version: 1\nentry_count: 1\n"
            "asset: guid=00000000-0000-4000-8000-000000000001 type=scene root=assets path=scenes/main.scene.txt\n");
  writeText(dir / "src" / "Launcher" / "Launcher.csproj", "<Project />");
  writeText(dir / "src" / "GameLogic" / "GameLogic.csproj", "<Project />");

  const auto missingRes = validateProjectOnDisk(dir, parsed.value());
  REQUIRE(missingRes.isErr());
  CHECK(missingRes.error().code == ProjectManifestErrorCode::MissingFile);

  writeText(dir / "gameplay" / "behavior" / "behavior_ir.json", "{}");
  writeText(dir / "gameplay" / "schedules" / "baseline.schedule.json", "{}");
  CHECK(validateProjectOnDisk(dir, parsed.value()).isOk());
  std::filesystem::remove_all(dir);
}

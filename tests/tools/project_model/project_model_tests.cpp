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
TEST_CASE("atlantis_doctor reports usage error (exit 2) and missing SDK (exit 1)", "[project_model][tool]") {
  const std::string exe = std::string("\"") + ATLANTIS_DOCTOR_EXECUTABLE + "\"";
  const int usageRc = std::system((exe + " --unknown-flag >nul 2>nul").c_str());
  CHECK(usageRc == 2);

  const auto missingDir = makeTempDir("missing_sdk");
  const int failRc = std::system((exe + " --sdk \"" + missingDir.string() + "\" --json >nul 2>nul").c_str());
  CHECK(failRc == 1);
  std::error_code ec;
  std::filesystem::remove_all(missingDir, ec);
}
#endif

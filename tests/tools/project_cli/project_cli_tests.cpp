#include <atlantis/tools/project_cli/project_cli.h>

#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <sstream>
#include <string>
#include <string_view>
#include <vector>

namespace {

namespace fs = std::filesystem;
namespace pcli = atlantis::tools::project_cli;
namespace pm = atlantis::tools::project_model;

struct TempDir {
  fs::path path;
  explicit TempDir(std::string_view suffix) : path(fs::temp_directory_path() / ("atlantis_pcli_test_" + std::string(suffix))) {
    std::error_code ec;
    fs::remove_all(path, ec);
    fs::create_directories(path, ec);
  }
  ~TempDir() {
    std::error_code ec;
    fs::remove_all(path, ec);
  }
};

[[nodiscard]] std::string readFile(const fs::path& p) {
  std::ifstream in(p, std::ios::binary);
  return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
}

[[nodiscard]] bool writeFile(const fs::path& p, std::string_view text) {
  std::error_code ec;
  fs::create_directories(p.parent_path(), ec);
  std::ofstream out(p, std::ios::binary | std::ios::trunc);
  out.write(text.data(), static_cast<std::streamsize>(text.size()));
  return static_cast<bool>(out);
}

}  // namespace

TEST_CASE("project and template name validation", "[project_cli]") {
  CHECK(pcli::isValidProjectName("CubeGame"));
  CHECK(pcli::isValidProjectName("Ruins_Adventure_01"));
  CHECK_FALSE(pcli::isValidProjectName(""));
  CHECK_FALSE(pcli::isValidProjectName("123Game"));
  CHECK_FALSE(pcli::isValidProjectName("My-Game"));
  CHECK_FALSE(pcli::isValidProjectName("../Escape"));
  CHECK_FALSE(pcli::isValidProjectName("With Space"));
  CHECK_FALSE(pcli::isValidProjectName(std::string(65, 'A')));

  CHECK(pcli::isValidTemplateName("blank_csharp"));
  CHECK(pcli::isValidTemplateName("sample-01"));
  CHECK_FALSE(pcli::isValidTemplateName(""));
  CHECK_FALSE(pcli::isValidTemplateName("../bad"));
  CHECK_FALSE(pcli::isValidTemplateName("a/b"));
}

TEST_CASE("CLI argument parsing matrix and error cases", "[project_cli]") {
  const auto parse = [](std::initializer_list<std::string_view> list) {
    std::vector<std::string_view> args(list);
    return pcli::parseProjectCliArgs(args);
  };

  auto help = parse({});
  REQUIRE(help.isOk());
  CHECK(help.value().kind == pcli::CommandKind::Help);

  auto create = parse({"create", "CubeCapstone", "--out", "D:/tmp/cube", "--template", "blank_csharp", "--sdk", "D:/sdk"});
  REQUIRE(create.isOk());
  CHECK(create.value().kind == pcli::CommandKind::Create);
  CHECK(create.value().name == "CubeCapstone");
  CHECK(create.value().outputDir == fs::path("D:/tmp/cube"));
  CHECK(create.value().sdkDir == fs::path("D:/sdk"));

  CHECK(parse({"create"}).isErr());
  CHECK(parse({"create", "1Bad", "--out", "x"}).isErr());
  CHECK(parse({"create", "GoodName"}).isErr());
  CHECK(parse({"create", "GoodName", "--out", "x", "--template", "../evil"}).isErr());

  auto build = parse({"build", "--project", "D:/p", "--config", "Release"});
  REQUIRE(build.isOk());
  CHECK(build.value().kind == pcli::CommandKind::Build);
  CHECK(build.value().config == "Release");
  CHECK(parse({"build", "--config", "RelWithDebInfo"}).isErr());

  auto run = parse({"run", "--max-frames", "12", "--remote-port", "0", "--record-replay", "out/rec.jsonl",
                    "--timing-json", "out/timing.json", "--save-dir", "out/saves", "--no-validation", "--skip-build"});
  REQUIRE(run.isOk());
  CHECK(run.value().maxFrames == 12);
  CHECK(run.value().remotePort == std::uint16_t{0});
  CHECK(run.value().recordReplayPath == fs::path("out/rec.jsonl"));
  CHECK(run.value().timingJsonPath == fs::path("out/timing.json"));
  CHECK(run.value().saveDir == fs::path("out/saves"));
  CHECK(run.value().noValidation);
  CHECK(run.value().skipBuild);
  CHECK(parse({"run", "--max-frames", "-1"}).isErr());
  CHECK(parse({"run", "--replay", "a.jsonl", "--record-replay", "b.jsonl"}).isErr());
  CHECK(parse({"build", "--save-dir", "out/saves"}).isErr());
  CHECK(parse({"test", "--frames", "3", "--save-dir", "out/saves"}).isOk());

  auto runReplay = parse({"run", "--replay", "in/rec.jsonl"});
  REQUIRE(runReplay.isOk());
  CHECK(runReplay.value().replayPath == fs::path("in/rec.jsonl"));

  auto test = parse({"test", "--frames", "8", "--json"});
  REQUIRE(test.isOk());
  CHECK(test.value().maxFrames == 8);
  CHECK(test.value().json);
  CHECK(parse({"test", "--frames", "0"}).isErr());
  CHECK(parse({"test", "--record-replay", "a.jsonl"}).isErr());

  auto testDefault = parse({"test", "--json"});
  REQUIRE(testDefault.isOk());
  CHECK(testDefault.value().maxFrames == 5);

  auto testReplay = parse({"test", "--replay", "in/rec.jsonl", "--timing-json", "out/t.json", "--json"});
  REQUIRE(testReplay.isOk());
  CHECK(testReplay.value().replayPath == fs::path("in/rec.jsonl"));
  CHECK(testReplay.value().timingJsonPath == fs::path("out/t.json"));
  CHECK_FALSE(testReplay.value().maxFrames.has_value());
  CHECK(testReplay.value().json);

  auto pub = parse({"publish", "--out", "D:/ship", "--self-contained"});
  REQUIRE(pub.isOk());
  CHECK(pub.value().config == "Release");
  CHECK(pub.value().selfContained);

  auto imp = parse({"import-gltf", "D:/models/ruin.gltf", "--project", "D:/p", "--name", "ruin_pillar", "--reimport", "--json"});
  REQUIRE(imp.isOk());
  CHECK(imp.value().kind == pcli::CommandKind::ImportGltf);
  CHECK(imp.value().sourcePath == fs::path("D:/models/ruin.gltf"));
  CHECK(imp.value().name == "ruin_pillar");
  CHECK(imp.value().reimport);
  CHECK(imp.value().json);
  CHECK(parse({"import-gltf"}).isErr());
  CHECK(parse({"import-gltf", "a.gltf", "--name", "../bad"}).isErr());

  auto chk = parse({"check", "--project", "D:/p", "--impact", "meshes/cube.mesh.txt", "--json"});
  REQUIRE(chk.isOk());
  CHECK(chk.value().kind == pcli::CommandKind::Check);
  CHECK(chk.value().impactQuery == "meshes/cube.mesh.txt");
  CHECK(chk.value().json);

  CHECK(parse({"bogus"}).isErr());
}

TEST_CASE("scaffoldProjectFromTemplate rewrites identifiers, stamps SemVer, and refuses non-empty target",
          "[project_cli]") {
  TempDir tmp("scaffold");
  const fs::path dst = tmp.path / "CubeCapstone";
  const pm::SemVer ver{0, 2, 3};

  auto created = pcli::scaffoldProjectFromTemplate(ATLANTIS_BLANK_CSHARP_TEMPLATE_DIR, dst, "CubeCapstone", ver);
  REQUIRE(created.isOk());

  auto manifest = pm::loadProjectManifest(dst / "atlantis.project.json");
  REQUIRE(manifest.isOk());
  CHECK(manifest.value().name == "CubeCapstone");
  CHECK(manifest.value().engineVersion == ver);
  CHECK(pm::validateProjectOnDisk(dst, manifest.value()).isOk());

  const std::string launcherProj = readFile(dst / "src/Launcher/Launcher.csproj");
  CHECK(launcherProj.find("<AssemblyName>CubeCapstone</AssemblyName>") != std::string::npos);
  CHECK(launcherProj.find("BlankProject") == std::string::npos);

  const std::string programCs = readFile(dst / "src/Launcher/Program.cs");
  CHECK(programCs.find("namespace CubeCapstone.Launcher;") != std::string::npos);
  CHECK(programCs.find("BlankProject") == std::string::npos);

  // Refuses non-empty target directory cleanly.
  auto second = pcli::scaffoldProjectFromTemplate(ATLANTIS_BLANK_CSHARP_TEMPLATE_DIR, dst, "CubeCapstone", ver);
  CHECK(second.isErr());
}

TEST_CASE("buildCookPlan reads assets and content gltf_import entries and rejects missing sources", "[project_cli]") {
  TempDir tmp("cookplan");
  auto created = pcli::scaffoldProjectFromTemplate(ATLANTIS_BLANK_CSHARP_TEMPLATE_DIR, tmp.path / "Demo", "Demo",
                                                   pm::SemVer{0, 1, 0});
  REQUIRE(created.isOk());
  auto manifest = pm::loadProjectManifest(tmp.path / "Demo" / "atlantis.project.json");
  REQUIRE(manifest.isOk());

  auto plan = pcli::buildCookPlan(tmp.path / "Demo", manifest.value());
  REQUIRE(plan.isOk());
  REQUIRE(plan.value().size() == 2);
  CHECK(plan.value()[0].kind == "mesh");
  CHECK(plan.value()[1].kind == "scene");

  // Spec 0209 R1: gltf_import under content/ is planned when present on disk and rejected when missing.
  const std::string withGltf =
      "atlantis_asset_catalog_source_version: 1\n"
      "entry_count: 1\n"
      "asset: guid=20300000-0000-4000-8000-000000000099 type=gltf_import root=content path=ruin/pillar.gltf\n";
  REQUIRE(writeFile(tmp.path / "Demo" / "assets/asset_catalog.txt", withGltf));
  auto missingGltf = pcli::buildCookPlan(tmp.path / "Demo", manifest.value());
  REQUIRE(missingGltf.isErr());

  REQUIRE(writeFile(tmp.path / "Demo" / "content/ruin/pillar.gltf", "{}"));
  auto gltfPlan = pcli::buildCookPlan(tmp.path / "Demo", manifest.value());
  REQUIRE(gltfPlan.isOk());
  REQUIRE(gltfPlan.value().size() == 1);
  CHECK(gltfPlan.value()[0].kind == "gltf_import");
  CHECK(gltfPlan.value()[0].rootToken == "content");
  CHECK(gltfPlan.value()[0].logicalPath == "ruin/pillar.gltf");
}

TEST_CASE("check fails cleanly if gameplay/scenes sidecars exist without SDK componentsTool", "[project_cli]") {
  TempDir tmp("check_sidecar_nosdk");
  const std::string sceneGuid = "21800000-0000-4000-8000-000000000001";
  const fs::path proj = tmp.path / "SidecarDemo";
  REQUIRE(writeFile(proj / "atlantis.project.json", R"({
    "schemaVersion": 1,
    "name": "SidecarDemo",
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
  })"));
  REQUIRE(writeFile(proj / "assets/asset_catalog.txt",
                    "atlantis_asset_catalog_source_version: 1\n"
                    "entry_count: 1\n"
                    "asset: guid=" + sceneGuid + " type=scene root=assets path=scenes/main.scene.txt\n"));
  REQUIRE(writeFile(proj / "assets/scenes/main.scene.txt",
                    "atlantis_scene_source_version: 7\n"
                    "node_count: 1\n"
                    "active_camera: none\n"
                    "node: node_id=1 guid=21800000-0000-4000-8000-000000000101 parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0\n"));

  // Legacy project with no gameplay/scenes/ passes offline check without SDK (T01).
  pcli::ParsedCommand cmd;
  cmd.kind = pcli::CommandKind::Check;
  cmd.projectDir = proj;
  cmd.json = true;
  std::ostringstream outOk, errOk;
  CHECK(pcli::runProjectCli(cmd, {}, outOk, errOk) == pcli::kExitOk);
  CHECK(outOk.str().find("\"ok\":true") != std::string::npos);

  // Adding a sidecar without resolvable SDK reports missing SDK componentsTool cleanly.
  REQUIRE(writeFile(proj / "gameplay/scenes" / (sceneGuid + ".components.json"), "{}"));
  std::ostringstream outFail, errFail;
  CHECK(pcli::runProjectCli(cmd, {}, outFail, errFail) == pcli::kExitCommandFailed);
  CHECK(errFail.str().find("gameplay/scenes") != std::string::npos);
}

TEST_CASE("src/tools/project_cli respects Atlantis Tools module boundaries", "[project_cli][module_boundary]") {
  const fs::path root(ATLANTIS_PROJECT_CLI_SOURCE_DIR);
  const std::vector<std::string_view> allowed = {
      "atlantis/tools/project_cli/",
      "atlantis/tools/project_model/",
      "atlantis/asset_system/",
      "atlantis/shader_system/",
      "atlantis/result.h",
  };
  std::size_t scannedFiles = 0;
  std::vector<std::string> violations;

  for (const auto& entry : fs::recursive_directory_iterator(root)) {
    const auto ext = entry.path().extension();
    if (!entry.is_regular_file() || (ext != ".h" && ext != ".cpp")) continue;
    ++scannedFiles;
    const bool isPublicHeader = entry.path().generic_string().find("/include/") != std::string::npos;
    const std::string text = readFile(entry.path());
    std::size_t at = 0;
    while ((at = text.find("#include", at)) != std::string::npos) {
      const auto open = text.find_first_of("<\"", at);
      const auto close = text.find_first_of(">\"", open + 1);
      const std::string target = text.substr(open + 1, close - open - 1);
      at = close;
      if (target.starts_with("atlantis/")) {
        const bool ok = std::any_of(allowed.begin(), allowed.end(),
                                    [&](std::string_view prefix) { return target.starts_with(prefix); });
        if (!ok) violations.push_back(entry.path().generic_string() + ": " + target);
      } else if (isPublicHeader && target == "windows.h") {
        violations.push_back(entry.path().generic_string() + ": OS header in public header");
      }
    }
  }
  REQUIRE(scannedFiles >= 4);
  std::string report;
  for (const auto& v : violations) report += v + '\n';
  INFO(report);
  CHECK(violations.empty());
}

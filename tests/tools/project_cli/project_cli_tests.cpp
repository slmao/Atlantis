#include <atlantis/tools/project_cli/project_cli.h>

#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <chrono>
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

  auto build = parse({"build", "--project", "D:/p", "--config", "Release", "--force-cook", "--json",
                      "--iteration-timing-json", "out/iter.json"});
  REQUIRE(build.isOk());
  CHECK(build.value().kind == pcli::CommandKind::Build);
  CHECK(build.value().config == "Release");
  CHECK(build.value().forceCook);
  CHECK(build.value().json);
  CHECK(build.value().iterationTimingJsonPath == fs::path("out/iter.json"));
  CHECK(parse({"build", "--config", "RelWithDebInfo"}).isErr());

  auto run = parse({"run", "--max-frames", "12", "--remote-port", "0", "--record-replay", "out/rec.jsonl",
                    "--timing-json", "out/timing.json", "--profile-json", "out/profile.json",
                    "--trace-json", "out/trace.json", "--fail-on-assertion",
                    "--iteration-timing-json", "out/iter_run.json",
                    "--save-dir", "out/saves", "--no-validation", "--present-mode", "Immediate",
                    "--skip-build", "--force-cook"});
  REQUIRE(run.isOk());
  CHECK(run.value().maxFrames == 12);
  CHECK(run.value().remotePort == std::uint16_t{0});
  CHECK(run.value().recordReplayPath == fs::path("out/rec.jsonl"));
  CHECK(run.value().timingJsonPath == fs::path("out/timing.json"));
  CHECK(run.value().profileJsonPath == fs::path("out/profile.json"));
  CHECK(run.value().traceJsonPath == fs::path("out/trace.json"));
  CHECK(run.value().failOnAssertion);
  CHECK(run.value().iterationTimingJsonPath == fs::path("out/iter_run.json"));
  CHECK(run.value().saveDir == fs::path("out/saves"));
  CHECK(run.value().noValidation);
  CHECK(run.value().presentMode == std::optional<std::string>("immediate"));
  CHECK(run.value().skipBuild);
  CHECK(run.value().forceCook);
  auto testPm = parse({"test", "--present-mode", "MAILBOX"});
  REQUIRE(testPm.isOk());
  CHECK(testPm.value().presentMode == std::optional<std::string>("mailbox"));
  CHECK(parse({"run", "--present-mode", "vsync"}).isErr());
  CHECK(parse({"build", "--present-mode", "immediate"}).isErr());
  CHECK(parse({"run", "--max-frames", "-1"}).isErr());
  CHECK(parse({"run", "--replay", "a.jsonl", "--record-replay", "b.jsonl"}).isErr());
  CHECK(parse({"build", "--save-dir", "out/saves"}).isErr());
  CHECK(parse({"build", "--profile-json", "out/p.json"}).isErr());
  CHECK(parse({"build", "--trace-json", "out/t.json"}).isErr());
  CHECK(parse({"build", "--fail-on-assertion"}).isErr());
  CHECK(parse({"test", "--frames", "3", "--save-dir", "out/saves", "--force-cook",
               "--profile-json", "out/p.json", "--trace-json", "out/t.json", "--fail-on-assertion",
               "--iteration-timing-json", "out/iter_test.json"}).isOk());
  CHECK(parse({"publish", "--force-cook"}).isErr());
  CHECK(parse({"publish", "--trace-json", "out/t.json"}).isErr());

  const std::string usage = pcli::usageText();
  CHECK(usage.find("--profile-json") != std::string::npos);
  CHECK(usage.find("--trace-json") != std::string::npos);
  CHECK(usage.find("--fail-on-assertion") != std::string::npos);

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

  auto testReplay = parse({"test", "--replay", "in/rec.jsonl", "--timing-json", "out/t.json",
                           "--profile-json", "out/p.json", "--trace-json", "out/tr.json",
                           "--fail-on-assertion", "--json"});
  REQUIRE(testReplay.isOk());
  CHECK(testReplay.value().replayPath == fs::path("in/rec.jsonl"));
  CHECK(testReplay.value().timingJsonPath == fs::path("out/t.json"));
  CHECK(testReplay.value().profileJsonPath == fs::path("out/p.json"));
  CHECK(testReplay.value().traceJsonPath == fs::path("out/tr.json"));
  CHECK(testReplay.value().failOnAssertion);
  CHECK_FALSE(testReplay.value().maxFrames.has_value());
  CHECK(testReplay.value().json);

  auto pub = parse({"publish", "--out", "D:/ship", "--self-contained"});
  REQUIRE(pub.isOk());
  CHECK(pub.value().config == "Release");
  CHECK(pub.value().publishTarget == "windows");
  CHECK(pub.value().selfContained);

  auto pubAndroid = parse({"publish", "--target", "android", "--out", "D:/ship-apk", "--config", "Debug"});
  REQUIRE(pubAndroid.isOk());
  CHECK(pubAndroid.value().publishTarget == "android");
  CHECK(pubAndroid.value().config == "Debug");
  CHECK(pubAndroid.value().outputDir == fs::path("D:/ship-apk"));
  CHECK(parse({"publish", "--target", "ios"}).isErr());
  CHECK(parse({"build", "--target", "android"}).isErr());
  CHECK(pcli::usageText().find("--target windows|android") != std::string::npos);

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
  CHECK(programCs.find("--profile-json") != std::string::npos);
  CHECK(programCs.find("--trace-json") != std::string::npos);
  CHECK(programCs.find("--fail-on-assertion") != std::string::npos);

  const std::string moduleCs = readFile(dst / "src/GameLogic/GameModule.cs");
  CHECK(moduleCs.find("class GameModule : SystemGameModule") != std::string::npos);
  CHECK(moduleCs.find("BlankProject") == std::string::npos);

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

TEST_CASE("incremental cook/components cache stamps and --no-restore eligibility (Spec 0223 R1)", "[project_cli]") {
  TempDir tmp("cache_0223");
  const fs::path proj = tmp.path / "Demo";
  const fs::path sdkRoot = tmp.path / "sdk";
  REQUIRE(pcli::scaffoldProjectFromTemplate(ATLANTIS_BLANK_CSHARP_TEMPLATE_DIR, proj, "Demo", pm::SemVer{0, 1, 0})
              .isOk());
  auto manifestRes = pm::loadProjectManifest(proj / "atlantis.project.json");
  REQUIRE(manifestRes.isOk());
  const pm::ProjectManifest& manifest = manifestRes.value();

  pm::SdkManifest sdk;
  sdk.engineVersion = pm::SemVer{0, 1, 0};
  sdk.tools.assetCooker = "bin/atlantis_asset_cooker.exe";
  sdk.tools.gltfImporter = "bin/atlantis_gltf_importer.exe";
  sdk.tools.componentsTool = "sdk/dotnet/Atlantis.ComponentsCli.dll";
  REQUIRE(writeFile(sdkRoot / "bin/atlantis_asset_cooker.exe", "cooker"));
  REQUIRE(writeFile(sdkRoot / "bin/atlantis_gltf_importer.exe", "importer"));
  REQUIRE(writeFile(sdkRoot / "sdk/dotnet/Atlantis.ComponentsCli.dll", "cli"));
  REQUIRE(writeFile(sdkRoot / "sdk/dotnet/Atlantis.Sdk.props", "<Project/>"));
  REQUIRE(writeFile(sdkRoot / "sdk/dotnet/Atlantis.Engine.dll", "engine"));
  REQUIRE(writeFile(sdkRoot / "sdk/dotnet/Atlantis.Engine.Generators.dll", "gen"));
  REQUIRE(writeFile(sdkRoot / "sdk/dotnet/Atlantis.Gameplay.dll", "gp"));

  auto plan = pcli::buildCookPlan(proj, manifest);
  REQUIRE(plan.isOk());
  const std::string stamp1 = pcli::computeCookCacheStamp(proj, manifest, sdkRoot, sdk, plan.value());
  const fs::path cookedDir = proj / ".atlantis/cooked";
  const std::string fakeCatalog =
      "atlantis_asset_catalog_version: 1\n"
      "record_count: 1\n"
      "record: guid=20300000-0000-4000-8000-000000000001 asset_id=0123456789abcdef type=scene "
      "source=assets:scenes/main.scene.txt artifact=scenes/main.ascene metadata=scenes/main.ascene.meta "
      "artifact_schema=1 source_schema=7 tool=atlantis_asset_cooker deps=0\n";
  REQUIRE(writeFile(cookedDir / "asset_catalog.txt", fakeCatalog));
  REQUIRE(writeFile(cookedDir / "scenes/main.ascene", "bin"));
  REQUIRE(writeFile(cookedDir / "scenes/main.ascene.meta", "meta"));
  REQUIRE(writeFile(cookedDir / ".atlantis_cook_stamp", stamp1));
  CHECK(pcli::isCookCacheFresh(cookedDir, stamp1));

  // Missing cooked artifact invalidates cache.
  fs::remove(cookedDir / "scenes/main.ascene");
  CHECK_FALSE(pcli::isCookCacheFresh(cookedDir, stamp1));
  REQUIRE(writeFile(cookedDir / "scenes/main.ascene", "bin"));
  CHECK(pcli::isCookCacheFresh(cookedDir, stamp1));

  // Editing a declared source asset changes stamp and invalidates cache.
  REQUIRE(writeFile(plan.value()[0].sourcePath, readFile(plan.value()[0].sourcePath) + "\n# edited\n"));
  const std::string stamp2 = pcli::computeCookCacheStamp(proj, manifest, sdkRoot, sdk, plan.value());
  CHECK(stamp2 != stamp1);
  CHECK_FALSE(pcli::isCookCacheFresh(cookedDir, stamp2));

  // --no-restore eligibility requires fresh project.assets.json for both Launcher and GameLogic.
  CHECK_FALSE(pcli::isNoRestoreEligible(proj, manifest, sdkRoot));
  const fs::path launcherAssets =
      (proj / fs::path(manifest.gameplay.launcherProject)).parent_path() / "obj/project.assets.json";
  const fs::path logicAssets =
      (proj / fs::path(manifest.gameplay.logicProject)).parent_path() / "obj/project.assets.json";
  REQUIRE(writeFile(launcherAssets, "{}"));
  REQUIRE(writeFile(logicAssets, "{}"));
  const auto futureTime = fs::file_time_type::clock::now() + std::chrono::seconds(10);
  fs::last_write_time(launcherAssets, futureTime);
  fs::last_write_time(logicAssets, futureTime);
  CHECK(pcli::isNoRestoreEligible(proj, manifest, sdkRoot));
  fs::last_write_time(proj / fs::path(manifest.gameplay.logicProject), futureTime + std::chrono::seconds(5));
  CHECK_FALSE(pcli::isNoRestoreEligible(proj, manifest, sdkRoot));

  // Components cache stamp hit and sidecar-edit invalidation.
  const fs::path logicDll = proj / "src/GameLogic/bin/Debug/net10.0/DemoLogic.dll";
  const fs::path sidecar = proj / "gameplay/scenes/20300000-0000-4000-8000-000000000001.components.json";
  const fs::path stageRoot = proj / ".atlantis";
  const fs::path manifestOut = cookedDir / "scene_components_manifest.json";
  REQUIRE(writeFile(logicDll, "dll"));
  REQUIRE(writeFile(sidecar, "{\"version\":1}"));
  REQUIRE(writeFile(stageRoot / "gameplay/scenes/20300000-0000-4000-8000-000000000001.components.json", "{}"));
  REQUIRE(writeFile(manifestOut, "{}"));
  const std::string cstamp1 =
      pcli::computeComponentsCacheStamp(sdkRoot, sdk, proj, cookedDir / "asset_catalog.txt", logicDll);
  REQUIRE(writeFile(cookedDir / ".atlantis_components_stamp", cstamp1));
  CHECK(pcli::isComponentsCacheFresh(proj, stageRoot, manifestOut, cstamp1));
  REQUIRE(writeFile(sidecar, "{\"version\":1,\"changed\":true}"));
  const std::string cstamp2 =
      pcli::computeComponentsCacheStamp(sdkRoot, sdk, proj, cookedDir / "asset_catalog.txt", logicDll);
  CHECK(cstamp2 != cstamp1);
  CHECK_FALSE(pcli::isComponentsCacheFresh(proj, stageRoot, manifestOut, cstamp2));
}

TEST_CASE("parseScriptDiagnostics and serializeIterationReportJson (Spec 0223 R2)", "[project_cli]") {
  const std::string raw =
      "  D:\\proj\\src\\GameLogic\\RuinsAdventureModule.cs(42,17): error CS1002: ; expected [D:\\proj\\src\\GameLogic\\GameLogic.csproj]\n"
      "  D:\\proj\\src\\GameLogic\\RuinsAdventureModule.cs(42,17): error CS1002: ; expected [D:\\proj\\src\\GameLogic\\GameLogic.csproj]\n"
      "  D:\\proj\\src\\GameLogic\\RuinsAdventureModule.cs(88,9): warning CS0219: The variable 'x' is assigned [D:\\proj\\src\\GameLogic\\GameLogic.csproj]\n"
      "[Atlantis] Unhandled exception in OnFixedTick: System.InvalidOperationException: m45_fault_probe\n"
      "   at Atlantis.Engine.GameHost.DispatchTick() in D:\\Atlantis\\src\\csharp\\Atlantis.Engine\\GameHost.cs:line 190\n"
      "   at RuinsAdventure.RuinsAdventureModule.OnStart() in D:\\proj\\src\\GameLogic\\RuinsAdventureModule.cs:line 64\n";

  const auto diags = pcli::parseScriptDiagnostics(raw);
  REQUIRE(diags.size() == 3);
  CHECK(diags[0].kind == "compiler");
  CHECK(diags[0].severity == "error");
  CHECK(diags[0].code == "CS1002");
  CHECK(diags[0].message == "; expected");
  CHECK(diags[0].file == "D:\\proj\\src\\GameLogic\\RuinsAdventureModule.cs");
  CHECK(diags[0].line == 42);
  CHECK(diags[0].column == 17);

  CHECK(diags[1].kind == "compiler");
  CHECK(diags[1].severity == "warning");
  CHECK(diags[1].code == "CS0219");
  CHECK(diags[1].line == 88);

  CHECK(diags[2].kind == "runtime");
  CHECK(diags[2].severity == "error");
  CHECK(diags[2].code == "InvalidOperationException");
  CHECK(diags[2].message == "m45_fault_probe");
  CHECK(diags[2].file == "D:\\proj\\src\\GameLogic\\RuinsAdventureModule.cs");
  CHECK(diags[2].line == 64);

  pcli::IterationTimingReport report;
  report.command = "build";
  report.ok = false;
  report.project = "RuinsAdventure";
  report.config = "Debug";
  report.cookMs = 1.25;
  report.buildMs = 812.5;
  report.totalMs = 815.0;
  report.cookCached = true;
  report.noRestoreUsed = true;
  report.diagnostics = diags;
  const std::string json = pcli::serializeIterationReportJson(report);
  CHECK(json.find("\"schema\":\"atlantis.iteration_report/1\"") != std::string::npos);
  CHECK(json.find("\"cookCached\":true") != std::string::npos);
  CHECK(json.find("\"noRestoreUsed\":true") != std::string::npos);
  CHECK(json.find("\"code\":\"CS1002\"") != std::string::npos);
  CHECK(json.find("\"line\":64") != std::string::npos);
}

TEST_CASE("resolveStandaloneTextureColorSpace and buildCookPlan texture/environment rules (Spec 0240 R1/R2)",
          "[project_cli][spec0240]") {
  // Extension authority rules
  auto dds = pcli::resolveStandaloneTextureColorSpace("textures/albedo.dds", true, false);
  REQUIRE(dds.isOk());
  CHECK(dds.value().empty());

  auto ddsUpper = pcli::resolveStandaloneTextureColorSpace("textures/normal.DDS", false, true);
  REQUIRE(ddsUpper.isOk());
  CHECK(ddsUpper.value().empty());

  auto cube = pcli::resolveStandaloneTextureColorSpace("textures/look.cube", false, false);
  REQUIRE(cube.isOk());
  CHECK(cube.value() == "unorm");

  // Explicit filename suffix wins over material reference roles
  auto explicitUnorm = pcli::resolveStandaloneTextureColorSpace("textures/packed_UNORM.png", true, true);
  REQUIRE(explicitUnorm.isOk());
  CHECK(explicitUnorm.value() == "unorm");

  auto explicitLinear = pcli::resolveStandaloneTextureColorSpace("textures/rough_linear.png", false, false);
  REQUIRE(explicitLinear.isOk());
  CHECK(explicitLinear.value() == "unorm");

  auto explicitSrgb = pcli::resolveStandaloneTextureColorSpace("textures/paint_srgb.png", false, true);
  REQUIRE(explicitSrgb.isOk());
  CHECK(explicitSrgb.value() == "srgb");

  // Material-role inference when unsuffixed
  auto colorOnly = pcli::resolveStandaloneTextureColorSpace("textures/albedo.png", true, false);
  REQUIRE(colorOnly.isOk());
  CHECK(colorOnly.value() == "srgb");

  auto dataOnly = pcli::resolveStandaloneTextureColorSpace("textures/brick_n.png", false, true);
  REQUIRE(dataOnly.isOk());
  CHECK(dataOnly.value() == "unorm");

  auto unreferenced = pcli::resolveStandaloneTextureColorSpace("textures/standalone.png", false, false);
  REQUIRE(unreferenced.isOk());
  CHECK(unreferenced.value() == "srgb");

  auto conflict = pcli::resolveStandaloneTextureColorSpace("textures/shared.png", true, true);
  REQUIRE(conflict.isErr());
  CHECK(conflict.error().find("ambiguous") != std::string::npos);

  // Full buildCookPlan check: multi-texture + HDR environment + material role inference + cache stamp
  TempDir td("spec0240_plan");
  const fs::path proj = td.path / "TexProj";
  REQUIRE(writeFile(proj / "assets/textures/concrete_albedo.png", "png"));
  REQUIRE(writeFile(proj / "assets/textures/concrete_normal.png", "png"));
  REQUIRE(writeFile(proj / "assets/textures/white.dds", "dds"));
  REQUIRE(writeFile(proj / "assets/environments/harbor.hdr", "hdr"));
  REQUIRE(writeFile(proj / "assets/materials/concrete.material.txt",
                    "atlantis_material_source_version: 10\n"
                    "kind: pbr_direct_lit\n"
                    "texture: 23700000-0000-4000-8000-000000000001\n"
                    "filter: linear\n"
                    "address_mode: repeat\n"
                    "base_color_factor: 1.0 1.0 1.0 1.0\n"
                    "metallic_factor: 0.0\n"
                    "roughness_factor: 0.9\n"
                    "normal_map: 23700000-0000-4000-8000-000000000002\n"));
  REQUIRE(writeFile(proj / "assets/asset_catalog.txt",
                    "atlantis_asset_catalog_source_version: 1\n"
                    "entry_count: 5\n"
                    "asset: guid=23700000-0000-4000-8000-000000000005 type=environment root=assets path=environments/harbor.hdr\n"
                    "asset: guid=23700000-0000-4000-8000-000000000004 type=material root=assets path=materials/concrete.material.txt\n"
                    "asset: guid=23700000-0000-4000-8000-000000000001 type=texture root=assets path=textures/concrete_albedo.png\n"
                    "asset: guid=23700000-0000-4000-8000-000000000002 type=texture root=assets path=textures/concrete_normal.png\n"
                    "asset: guid=23700000-0000-4000-8000-000000000003 type=texture root=assets path=textures/white.dds\n"));

  pm::ProjectManifest manifest;
  manifest.name = "TexProj";
  manifest.assetsRoot = "assets";
  manifest.catalogSource = "assets/asset_catalog.txt";
  auto plan = pcli::buildCookPlan(proj, manifest);
  REQUIRE(plan.isOk());
  REQUIRE(plan.value().size() == 5);

  const auto findStep = [&](std::string_view logical) -> const pcli::CookStep* {
    for (const auto& s : plan.value()) {
      if (s.logicalPath == logical) return &s;
    }
    return nullptr;
  };
  const auto* sAlbedo = findStep("textures/concrete_albedo.png");
  const auto* sNormal = findStep("textures/concrete_normal.png");
  const auto* sDds = findStep("textures/white.dds");
  const auto* sEnv = findStep("environments/harbor.hdr");
  REQUIRE(sAlbedo != nullptr);
  REQUIRE(sNormal != nullptr);
  REQUIRE(sDds != nullptr);
  REQUIRE(sEnv != nullptr);
  CHECK(sAlbedo->guid == "23700000-0000-4000-8000-000000000001");
  CHECK(sAlbedo->colorSpace == "srgb");
  CHECK(sNormal->guid == "23700000-0000-4000-8000-000000000002");
  CHECK(sNormal->colorSpace == "unorm");
  CHECK(sDds->guid == "23700000-0000-4000-8000-000000000003");
  CHECK(sDds->colorSpace.empty());
  CHECK(sEnv->guid == "23700000-0000-4000-8000-000000000005");

  // Cook cache stamp must change when resolved colorSpace changes.
  pm::SdkManifest sdk;
  sdk.engineVersion = {0, 1, 0};
  const std::string stamp1 = pcli::computeCookCacheStamp(proj, manifest, td.path, sdk, plan.value());
  auto modifiedPlan = plan.value();
  for (auto& s : modifiedPlan) {
    if (s.logicalPath == "textures/concrete_albedo.png") s.colorSpace = "unorm";
  }
  const std::string stamp2 = pcli::computeCookCacheStamp(proj, manifest, td.path, sdk, modifiedPlan);
  CHECK(stamp1 != stamp2);

  // Dual color + data reference on same unsuffixed PNG fails buildCookPlan fast.
  REQUIRE(writeFile(proj / "assets/materials/concrete.material.txt",
                    "atlantis_material_source_version: 10\n"
                    "kind: pbr_direct_lit\n"
                    "texture: 23700000-0000-4000-8000-000000000001\n"
                    "filter: linear\n"
                    "address_mode: repeat\n"
                    "base_color_factor: 1.0 1.0 1.0 1.0\n"
                    "metallic_factor: 0.0\n"
                    "roughness_factor: 0.9\n"
                    "normal_map: 23700000-0000-4000-8000-000000000001\n"));
  auto badPlan = pcli::buildCookPlan(proj, manifest);
  REQUIRE(badPlan.isErr());
  CHECK(badPlan.error().find("ambiguous") != std::string::npos);
}

TEST_CASE("extractGlbJsonChunk and import-gltf .glb CLI parsing (Spec 0240 R4)", "[project_cli][spec0240]") {
  auto makeGlb = [](std::string json, std::string bin = {}) {
    while (json.size() % 4 != 0) json.push_back(' ');
    while (bin.size() % 4 != 0) bin.push_back('\0');
    const std::uint32_t total =
        static_cast<std::uint32_t>(12 + 8 + json.size() + (bin.empty() ? 0 : (8 + bin.size())));
    std::string out;
    auto putU32 = [&](std::uint32_t v) {
      for (int b = 0; b < 4; ++b) out.push_back(static_cast<char>((v >> (8 * b)) & 0xFFu));
    };
    out += "glTF";
    putU32(2u);
    putU32(total);
    putU32(static_cast<std::uint32_t>(json.size()));
    out += "JSON";
    out += json;
    if (!bin.empty()) {
      putU32(static_cast<std::uint32_t>(bin.size()));
      out.append("BIN\0", 4);
      out += bin;
    }
    return out;
  };

  // Valid GLB with fake "uri" bytes inside BIN chunk (must NOT leak into chunk 0 JSON).
  const std::string validGlb = makeGlb("{\"asset\":{\"version\":\"2.0\"}}", "\"uri\":\"../evil.bin\"");
  auto parsed = pcli::extractGlbJsonChunk(validGlb);
  REQUIRE(parsed.isOk());
  CHECK(parsed.value().find("\"version\":\"2.0\"") != std::string::npos);
  CHECK(parsed.value().find("evil.bin") == std::string::npos);

  // Rejection cases
  CHECK(pcli::extractGlbJsonChunk("short").isErr());
  std::string badMagic = validGlb;
  badMagic[0] = 'X';
  CHECK(pcli::extractGlbJsonChunk(badMagic).isErr());

  std::string v1 = validGlb;
  v1[4] = 1;
  CHECK(pcli::extractGlbJsonChunk(v1).isErr());

  std::string truncated = validGlb.substr(0, validGlb.size() - 4);
  CHECK(pcli::extractGlbJsonChunk(truncated).isErr());

  std::string badChunkType = validGlb;
  badChunkType[16] = 'B';
  CHECK(pcli::extractGlbJsonChunk(badChunkType).isErr());

  // CLI argument parsing & help text advertise .glb
  CHECK(pcli::usageText().find("<file.gltf|file.glb>") != std::string::npos);
  const std::vector<std::string_view> argv = {"import-gltf", "C:/art/rifleman.glb", "--name", "rifleman", "--reimport",
                                              "--json"};
  auto cmd = pcli::parseProjectCliArgs(argv);
  REQUIRE(cmd.isOk());
  CHECK(cmd.value().kind == pcli::CommandKind::ImportGltf);
  CHECK(cmd.value().sourcePath == fs::path("C:/art/rifleman.glb"));
  CHECK(cmd.value().name == "rifleman");
  CHECK(cmd.value().reimport);
  CHECK(cmd.value().json);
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

TEST_CASE("computeUiCacheStamp, isUiCacheFresh, and iteration_report ui fields (Spec 0245 R4)", "[project_cli]") {
  TempDir tmp("ui_stamp_test");
  const fs::path sdkRoot = tmp.path / "sdk";
  const fs::path projRoot = tmp.path / "proj";
  const fs::path uiSrc = projRoot / "assets" / "ui";
  const fs::path uiOut = projRoot / "cooked" / "ui_package";
  REQUIRE(writeFile(sdkRoot / "sdk" / "dotnet" / "ui_tool" / "Atlantis.Ui.Cli.dll", "tool-v1"));
  REQUIRE(writeFile(uiSrc / "title.ui.json", "{\"schema\":\"atlantis.ui/1\"}"));

  pm::SdkManifest sdk;
  sdk.engineVersion = {0, 1, 0};
  sdk.tools.uiTool = "sdk/dotnet/ui_tool/Atlantis.Ui.Cli.dll";

  const std::string stamp1 = pcli::computeUiCacheStamp(sdkRoot, sdk, projRoot);
  CHECK_FALSE(pcli::isUiCacheFresh(uiOut, stamp1));
  REQUIRE(writeFile(uiOut / "ui_package_manifest.json", "{\"schema\":\"atlantis.ui_package/1\"}"));
  REQUIRE(writeFile(uiOut.parent_path() / ".atlantis_ui_stamp", stamp1));
  CHECK(pcli::isUiCacheFresh(uiOut, stamp1));

  // Mutating UI source invalidates stamp immediately.
  REQUIRE(writeFile(uiSrc / "title.ui.json", "{\"schema\":\"atlantis.ui/1\",\"id\":\"changed\"}"));
  const std::string stamp2 = pcli::computeUiCacheStamp(sdkRoot, sdk, projRoot);
  CHECK(stamp2 != stamp1);
  CHECK_FALSE(pcli::isUiCacheFresh(uiOut, stamp2));

  pcli::IterationTimingReport rep;
  rep.command = "build";
  rep.ok = true;
  rep.uiMs = 12.5;
  rep.uiCached = true;
  const std::string json = pcli::serializeIterationReportJson(rep);
  CHECK(json.find("\"uiMs\":12.50") != std::string::npos);
  CHECK(json.find("\"uiCached\":true") != std::string::npos);
}

TEST_CASE("computeAnimCacheStamp, isAnimCacheFresh, iteration_report anim fields, and authoring-binary guard (Spec 0305 R3)", "[project_cli]") {
  TempDir tmp("anim_stamp_test");
  const fs::path sdkRoot = tmp.path / "sdk";
  const fs::path projRoot = tmp.path / "proj";
  const fs::path animSrc = projRoot / "assets" / "animations";
  const fs::path animOut = projRoot / "cooked" / "anim_package";
  REQUIRE(writeFile(sdkRoot / "sdk" / "dotnet" / "anim_tool" / "Atlantis.Animation.Cli.dll", "anim-tool-v1"));
  REQUIRE(writeFile(animSrc / "hero.animcontroller.json", "{\"schemaVersion\":\"atlantis.anim_controller/1\"}"));
  REQUIRE(writeFile(animSrc / "hero.clipmeta.json", "{\"schemaVersion\":\"atlantis.anim_clip_meta/1\"}"));

  pm::SdkManifest sdk;
  sdk.engineVersion = {0, 1, 0};
  sdk.tools.animTool = "sdk/dotnet/anim_tool/Atlantis.Animation.Cli.dll";

  const std::string stamp1 = pcli::computeAnimCacheStamp(sdkRoot, sdk, projRoot);
  CHECK_FALSE(pcli::isAnimCacheFresh(animOut, stamp1));
  REQUIRE(writeFile(animOut / "anim_package.manifest.json", "{\"schemaVersion\":\"atlantis.anim_package/1\"}"));
  CHECK_FALSE(pcli::isAnimCacheFresh(animOut, stamp1));  // requires anim_dependencies.json too
  REQUIRE(writeFile(animOut / "anim_dependencies.json", "{\"schemaVersion\":\"atlantis.anim_dependencies/1\"}"));
  REQUIRE(writeFile(animOut.parent_path() / ".atlantis_anim_stamp", stamp1));
  CHECK(pcli::isAnimCacheFresh(animOut, stamp1));

  // Mutating an animation source file invalidates cache stamp immediately.
  REQUIRE(writeFile(animSrc / "hero.clipmeta.json", "{\"schemaVersion\":\"atlantis.anim_clip_meta/1\",\"events\":[]}"));
  const std::string stamp2 = pcli::computeAnimCacheStamp(sdkRoot, sdk, projRoot);
  CHECK(stamp2 != stamp1);
  CHECK_FALSE(pcli::isAnimCacheFresh(animOut, stamp2));

  pcli::IterationTimingReport rep;
  rep.command = "build";
  rep.ok = true;
  rep.animMs = 8.25;
  rep.animCached = true;
  const std::string json = pcli::serializeIterationReportJson(rep);
  CHECK(json.find("\"animMs\":8.25") != std::string::npos);
  CHECK(json.find("\"animCached\":true") != std::string::npos);

  // Authoring-binary publish boundary enforcement (ADR 0286 / ADR 0339).
  const fs::path cleanPkg = tmp.path / "clean_pkg";
  REQUIRE(writeFile(cleanPkg / "Atlantis.Engine.dll", "ok"));
  REQUIRE(writeFile(cleanPkg / "cooked" / "anim_package" / "anim_package.manifest.json", "{}"));
  CHECK_FALSE(pcli::findForbiddenPublishedAuthoringBinary(cleanPkg).has_value());

  const fs::path badAnimAuth = tmp.path / "bad_anim_auth";
  REQUIRE(writeFile(badAnimAuth / "Atlantis.Animation.Authoring.dll", "forbidden"));
  auto foundAuth = pcli::findForbiddenPublishedAuthoringBinary(badAnimAuth);
  REQUIRE(foundAuth.has_value());
  CHECK(*foundAuth == "Atlantis.Animation.Authoring.dll");

  const fs::path badAnimCli = tmp.path / "bad_anim_cli";
  REQUIRE(writeFile(badAnimCli / "tools" / "Atlantis.Animation.Cli.dll", "forbidden"));
  auto foundCli = pcli::findForbiddenPublishedAuthoringBinary(badAnimCli);
  REQUIRE(foundCli.has_value());
  CHECK(*foundCli == "Atlantis.Animation.Cli.dll");
}

TEST_CASE("computeVfxCacheStamp, isVfxCacheFresh, iteration_report vfx fields, and VFX publish leak guard (Spec 0310 R3)", "[project_cli]") {
  TempDir tmp("vfx_stamp_test");
  const fs::path sdkRoot = tmp.path / "sdk";
  const fs::path projRoot = tmp.path / "proj";
  const fs::path vfxSrc = projRoot / "assets" / "vfx";
  const fs::path vfxOut = projRoot / "cooked" / "vfx_package";
  REQUIRE(writeFile(sdkRoot / "sdk" / "dotnet" / "vfx_tool" / "Atlantis.Vfx.Cli.dll", "vfx-tool-v1"));
  REQUIRE(writeFile(projRoot / "assets" / "asset_catalog.txt", "atlantis_asset_catalog_source_version: 1\nentry_count: 0\n"));
  REQUIRE(writeFile(vfxSrc / "impact_metal.vfx.json", "{\"schema\":\"atlantis.vfx/1\",\"id\":\"fx.impact_metal\"}"));

  pm::SdkManifest sdk;
  sdk.engineVersion = {0, 1, 0};
  sdk.tools.vfxTool = "sdk/dotnet/vfx_tool/Atlantis.Vfx.Cli.dll";

  const std::string stamp1 = pcli::computeVfxCacheStamp(sdkRoot, sdk, projRoot);
  CHECK_FALSE(pcli::isVfxCacheFresh(vfxOut, stamp1));
  REQUIRE(writeFile(vfxOut / "vfx_package.manifest.json", "{\"schema\":\"atlantis.vfx_package/1\"}"));
  CHECK_FALSE(pcli::isVfxCacheFresh(vfxOut, stamp1));  // requires vfx_dependencies.json too
  REQUIRE(writeFile(vfxOut / "vfx_dependencies.json", "{\"schema\":\"atlantis.vfx_dependencies/1\"}"));
  REQUIRE(writeFile(vfxOut.parent_path() / ".atlantis_vfx_stamp", stamp1));
  CHECK(pcli::isVfxCacheFresh(vfxOut, stamp1));

  // Mutating a .vfx.json source file invalidates cache stamp immediately.
  REQUIRE(writeFile(vfxSrc / "impact_metal.vfx.json", "{\"schema\":\"atlantis.vfx/1\",\"id\":\"fx.impact_metal\",\"seed\":99}"));
  const std::string stamp2 = pcli::computeVfxCacheStamp(sdkRoot, sdk, projRoot);
  CHECK(stamp2 != stamp1);
  CHECK_FALSE(pcli::isVfxCacheFresh(vfxOut, stamp2));

  // Mutating assets/asset_catalog.txt also invalidates cache stamp (StaticMesh / texture GUID dependency).
  REQUIRE(writeFile(projRoot / "assets" / "asset_catalog.txt",
                    "atlantis_asset_catalog_source_version: 1\nentry_count: 1\n"));
  const std::string stamp3 = pcli::computeVfxCacheStamp(sdkRoot, sdk, projRoot);
  CHECK(stamp3 != stamp2);
  CHECK(stamp3.starts_with("vfx_stamp_v2\n"));

  // Spec 0318 R4: Adding or mutating .png/.atex textures under assets/vfx, assets/textures, or content/vfx
  // invalidates the VFX incremental cache stamp, while unrelated assets/ui/*.png edits do NOT thrash it.
  REQUIRE(writeFile(vfxSrc / "textures" / "spark.png", "png-v1"));
  const std::string stamp4 = pcli::computeVfxCacheStamp(sdkRoot, sdk, projRoot);
  CHECK(stamp4 != stamp3);
  CHECK(stamp4.find("vfx_tex=assets/vfx/textures/spark.png|") != std::string::npos);

  REQUIRE(writeFile(vfxSrc / "textures" / "spark.png", "png-v2-modified-bytes"));
  const std::string stamp5 = pcli::computeVfxCacheStamp(sdkRoot, sdk, projRoot);
  CHECK(stamp5 != stamp4);

  REQUIRE(writeFile(projRoot / "assets" / "textures" / "beam.ATEX", "atex-v1"));
  const std::string stamp6 = pcli::computeVfxCacheStamp(sdkRoot, sdk, projRoot);
  CHECK(stamp6 != stamp5);
  CHECK(stamp6.find("vfx_tex=assets/textures/beam.ATEX|") != std::string::npos);

  REQUIRE(writeFile(projRoot / "content" / "vfx" / "smoke.png", "content-vfx-png"));
  const std::string stamp7 = pcli::computeVfxCacheStamp(sdkRoot, sdk, projRoot);
  CHECK(stamp7 != stamp6);
  CHECK(stamp7.find("vfx_tex=content/vfx/smoke.png|") != std::string::npos);

  // Unrelated UI PNG under assets/ui/ must NOT invalidate the VFX cache stamp!
  REQUIRE(writeFile(projRoot / "assets" / "ui" / "hud_icon.png", "ui-png-v1"));
  const std::string stamp8 = pcli::computeVfxCacheStamp(sdkRoot, sdk, projRoot);
  CHECK(stamp8 == stamp7);

  pcli::IterationTimingReport rep;
  rep.command = "build";
  rep.ok = true;
  rep.vfxMs = 6.75;
  rep.vfxCached = true;
  const std::string json = pcli::serializeIterationReportJson(rep);
  CHECK(json.find("\"vfxMs\":6.75") != std::string::npos);
  CHECK(json.find("\"vfxCached\":true") != std::string::npos);

  // Publish boundary enforcement for VFX authoring/CLI binaries and raw .vfx.json sources (ADR 0344),
  // while explicitly allowing staged cooked/vfx_package/textures/*.{png,atex} (Spec 0316-0318).
  const fs::path cleanPkg = tmp.path / "clean_vfx_pkg";
  REQUIRE(writeFile(cleanPkg / "Atlantis.Engine.dll", "ok"));
  REQUIRE(writeFile(cleanPkg / "cooked" / "vfx_package" / "vfx_package.manifest.json", "{}"));
  REQUIRE(writeFile(cleanPkg / "cooked" / "vfx_package" / "fx_impact_metal.avfx", "AVFX"));
  REQUIRE(writeFile(cleanPkg / "cooked" / "vfx_package" / "textures" / "spark.png", "PNG"));
  REQUIRE(writeFile(cleanPkg / "cooked" / "vfx_package" / "textures" / "beam.atex", "ATLTEX"));
  CHECK_FALSE(pcli::findForbiddenPublishedAuthoringBinary(cleanPkg).has_value());

  const fs::path badVfxAuth = tmp.path / "bad_vfx_auth";
  REQUIRE(writeFile(badVfxAuth / "Atlantis.Vfx.Authoring.dll", "forbidden"));
  auto foundVfxAuth = pcli::findForbiddenPublishedAuthoringBinary(badVfxAuth);
  REQUIRE(foundVfxAuth.has_value());
  CHECK(*foundVfxAuth == "Atlantis.Vfx.Authoring.dll");

  const fs::path badVfxCli = tmp.path / "bad_vfx_cli";
  REQUIRE(writeFile(badVfxCli / "tools" / "Atlantis.Vfx.Cli.dll", "forbidden"));
  auto foundVfxCli = pcli::findForbiddenPublishedAuthoringBinary(badVfxCli);
  REQUIRE(foundVfxCli.has_value());
  CHECK(*foundVfxCli == "Atlantis.Vfx.Cli.dll");

  const fs::path badVfxSrc = tmp.path / "bad_vfx_src";
  REQUIRE(writeFile(badVfxSrc / "cooked" / "vfx_package" / "impact_metal.vfx.json", "{}"));
  auto foundVfxSrc = pcli::findForbiddenPublishedAuthoringBinary(badVfxSrc);
  REQUIRE(foundVfxSrc.has_value());
  CHECK(*foundVfxSrc == "impact_metal.vfx.json");
}

TEST_CASE("computeCookCacheStamp tracks sibling *.anim.gltf and computeAnimCacheStamp tracks cooked imports (Spec 0315 R4)", "[project_cli]") {
  TempDir tmp("anim_append_stamp");
  const fs::path sdkRoot = tmp.path / "sdk";
  const fs::path projRoot = tmp.path / "proj";
  const fs::path heroDir = projRoot / "content" / "ruins_hero";
  const fs::path heroGltf = heroDir / "ruins_hero.gltf";
  const fs::path celAnimGltf = heroDir / "ruins_hero_celebrate.anim.gltf";
  REQUIRE(writeFile(sdkRoot / "bin" / "atlantis_asset_cooker.exe", "cooker"));
  REQUIRE(writeFile(sdkRoot / "bin" / "atlantis_gltf_importer.exe", "importer"));
  REQUIRE(writeFile(sdkRoot / "sdk" / "dotnet" / "anim_tool" / "Atlantis.Animation.Cli.dll", "animtool"));
  REQUIRE(writeFile(projRoot / "atlantis.project.json", "{\"schemaVersion\":1,\"name\":\"Demo\"}"));
  REQUIRE(writeFile(projRoot / "assets" / "asset_catalog.txt",
                    "atlantis_asset_catalog_source_version: 1\nentry_count: 1\n"
                    "asset: guid=21600000-0000-4000-8000-000000000011 type=gltf_import root=content path=ruins_hero/ruins_hero.gltf\n"));
  REQUIRE(writeFile(heroGltf, "{\"asset\":{\"version\":\"2.0\"}}"));

  pm::ProjectManifest proj;
  proj.name = "Demo";
  proj.assetsRoot = "assets";
  proj.catalogSource = "assets/asset_catalog.txt";
  proj.cookedDir = ".atlantis/cooked";
  pm::SdkManifest sdk;
  sdk.engineVersion = {0, 1, 0};
  sdk.tools.assetCooker = "bin/atlantis_asset_cooker.exe";
  sdk.tools.gltfImporter = "bin/atlantis_gltf_importer.exe";
  sdk.tools.animTool = "sdk/dotnet/anim_tool/Atlantis.Animation.Cli.dll";

  const std::vector<pcli::CookStep> steps = {
      pcli::CookStep{.kind = "gltf_import",
                     .rootToken = "content",
                     .logicalPath = "ruins_hero/ruins_hero.gltf",
                     .sourcePath = heroGltf,
                     .guid = "21600000-0000-4000-8000-000000000011",
                     .colorSpace = ""}};
  const std::string stampNoAppend = pcli::computeCookCacheStamp(projRoot, proj, sdkRoot, sdk, steps);
  REQUIRE(writeFile(celAnimGltf, "{\"asset\":{\"version\":\"2.0\"},\"animations\":[{\"name\":\"Celebrate\"}]}"));
  const std::string stampWithAppend = pcli::computeCookCacheStamp(projRoot, proj, sdkRoot, sdk, steps);
  CHECK(stampWithAppend != stampNoAppend);
  CHECK(stampWithAppend.find("anim_append=ruins_hero_celebrate.anim.gltf|") != std::string::npos);

  REQUIRE(writeFile(celAnimGltf, "{\"asset\":{\"version\":\"2.0\"},\"animations\":[{\"name\":\"CelebrateV2\"}]}"));
  const std::string stampUpdatedAppend = pcli::computeCookCacheStamp(projRoot, proj, sdkRoot, sdk, steps);
  CHECK(stampUpdatedAppend != stampWithAppend);

  // computeAnimCacheStamp tracks cooked .animlib.json and appended .aanim under .atlantis/cooked/imports.
  const fs::path cookedImportDir = projRoot / ".atlantis" / "cooked" / "imports" / "ruins_hero" / "import";
  const std::string animStamp0 = pcli::computeAnimCacheStamp(sdkRoot, sdk, projRoot);
  REQUIRE(writeFile(cookedImportDir / "ruins_hero.animlib.json", "{\"schemaVersion\":\"atlantis.anim_library/1\"}"));
  const std::string animStamp1 = pcli::computeAnimCacheStamp(sdkRoot, sdk, projRoot);
  CHECK(animStamp1 != animStamp0);
  REQUIRE(writeFile(cookedImportDir / "ruins_hero_celebrate.aanim", "AANM_V1"));
  const std::string animStamp2 = pcli::computeAnimCacheStamp(sdkRoot, sdk, projRoot);
  CHECK(animStamp2 != animStamp1);
}

TEST_CASE("Spec 0329: resolveProjectTextureCookOptions routes Desktop to BC7, Mobile/Apple to ASTC 4x4, and keys cook stamp",
          "[project_cli][spec0329]") {
  pm::ProjectManifest proj;
  proj.name = "TexProj";
  proj.assetsRoot = "assets";
  proj.catalogSource = "assets/asset_catalog.txt";
  proj.cookedDir = ".atlantis/cooked";
  CHECK(proj.textureCompression == "auto");
  CHECK(proj.generateMipmaps == true);

  for (const std::string_view desktop : {"windows", "linux"}) {
    const auto opts = pcli::resolveProjectTextureCookOptions(proj, desktop);
    REQUIRE(opts.isOk());
    CHECK(opts.value().resolvedFormat == "bc7");
    CHECK(opts.value().generateMipmaps == true);
  }
  for (const std::string_view mobileApple : {"android", "macos", "ios"}) {
    const auto opts = pcli::resolveProjectTextureCookOptions(proj, mobileApple);
    REQUIRE(opts.isOk());
    CHECK(opts.value().resolvedFormat == "astc4x4");
    CHECK(opts.value().generateMipmaps == true);
  }

  // Explicit CLI overrides supersede manifest defaults.
  const auto overrideRgba = pcli::resolveProjectTextureCookOptions(proj, "windows", std::string("rgba8"), true);
  REQUIRE(overrideRgba.isOk());
  CHECK(overrideRgba.value().resolvedFormat == "rgba8");
  CHECK(overrideRgba.value().generateMipmaps == false);

  // CLI argument parser accepts --texture-format and --no-mipmaps on build and publish.
  {
    const std::array<std::string_view, 5> args{"build", "--texture-format", "astc4x4", "--no-mipmaps", "--force-cook"};
    const auto parsed = pcli::parseProjectCliArgs(args);
    REQUIRE(parsed.isOk());
    REQUIRE(parsed.value().textureFormat.has_value());
    CHECK(*parsed.value().textureFormat == "astc4x4");
    CHECK(parsed.value().noMipmaps == true);
  }
  {
    const std::array<std::string_view, 3> badArgs{"build", "--texture-format", "bc1"};
    CHECK(pcli::parseProjectCliArgs(badArgs).isErr());
  }

  // Cook cache stamp changes when switching target platform / format / mipmaps.
  TempDir tmp("tex_stamp");
  const fs::path sdkRoot = tmp.path / "sdk";
  const fs::path projRoot = tmp.path / "proj";
  REQUIRE(writeFile(sdkRoot / "bin" / "atlantis_asset_cooker.exe", "c"));
  REQUIRE(writeFile(sdkRoot / "bin" / "atlantis_gltf_importer.exe", "i"));
  REQUIRE(writeFile(projRoot / "atlantis.project.json", "{}"));
  REQUIRE(writeFile(projRoot / "assets" / "asset_catalog.txt", ""));
  pm::SdkManifest sdk;
  sdk.engineVersion = {0, 1, 0};
  sdk.tools.assetCooker = "bin/atlantis_asset_cooker.exe";
  sdk.tools.gltfImporter = "bin/atlantis_gltf_importer.exe";

  const std::string stampWin = pcli::computeCookCacheStamp(
      projRoot, proj, sdkRoot, sdk, {}, pcli::TextureCookOptions{"windows", "bc7", true});
  const std::string stampAndroid = pcli::computeCookCacheStamp(
      projRoot, proj, sdkRoot, sdk, {}, pcli::TextureCookOptions{"android", "astc4x4", true});
  const std::string stampNoMips = pcli::computeCookCacheStamp(
      projRoot, proj, sdkRoot, sdk, {}, pcli::TextureCookOptions{"windows", "bc7", false});
  CHECK(stampWin != stampAndroid);
  CHECK(stampWin != stampNoMips);
  CHECK(stampWin.find("tex_format=bc7\n") != std::string::npos);
  CHECK(stampAndroid.find("tex_format=astc4x4\n") != std::string::npos);
}

TEST_CASE("Spec 0373: stageProjectRuntimeData and computePackageContentSha256 catch same-length binary edits",
          "[project_cli][spec0373]") {
  TempDir tmp("spec0373_rtdata");
  const fs::path projRoot = tmp.path / "proj";
  const fs::path pkgRoot = tmp.path / "pkg";
  REQUIRE(writeFile(projRoot / "gameplay" / "behavior" / "behavior_ir.json", "{\"v\":1}\n"));
  REQUIRE(writeFile(projRoot / "gameplay" / "schedules" / "baseline.schedule.json", "{\"s\":1}\n"));
  REQUIRE(writeFile(projRoot / "custom_data" / "blob.bin", "AAAA"));
  REQUIRE(writeFile(pkgRoot / "cooked" / "mesh.amesh", "BIN1"));
  REQUIRE(writeFile(pkgRoot / "atlantis.project.json", "{}"));

  pm::ProjectManifest proj;
  proj.runtimeData = {"gameplay/behavior/behavior_ir.json", "gameplay/schedules", "custom_data/blob.bin"};
  const auto staged = pcli::stageProjectRuntimeData(projRoot, proj, pkgRoot);
  REQUIRE(staged.isOk());
  REQUIRE(staged.value().size() == 3);
  CHECK(readFile(pkgRoot / "gameplay" / "behavior" / "behavior_ir.json") == "{\"v\":1}\n");
  CHECK(readFile(pkgRoot / "gameplay" / "schedules" / "baseline.schedule.json") == "{\"s\":1}\n");
  CHECK(readFile(pkgRoot / "custom_data" / "blob.bin") == "AAAA");

  const std::string sha1 = pcli::computePackageContentSha256(pkgRoot, staged.value());
  REQUIRE(sha1.size() == 64);
  CHECK(sha1 == pcli::computePackageContentSha256(pkgRoot, staged.value()));

  // Same-length binary mutation in cooked/ and in runtimeData must both invalidate contentSha256 (R15).
  REQUIRE(writeFile(pkgRoot / "cooked" / "mesh.amesh", "BIN2"));
  const std::string sha2 = pcli::computePackageContentSha256(pkgRoot, staged.value());
  CHECK(sha2 != sha1);

  REQUIRE(writeFile(pkgRoot / "custom_data" / "blob.bin", "AAAB"));
  const std::string sha3 = pcli::computePackageContentSha256(pkgRoot, staged.value());
  CHECK(sha3 != sha2);

  // Authoring/bridge assemblies remain rejected in staged packages.
  REQUIRE(writeFile(pkgRoot / "Atlantis.PrototypeBridge.dll", "x"));
  const auto forbidden = pcli::findForbiddenPublishedAuthoringBinary(pkgRoot);
  REQUIRE(forbidden.has_value());
  CHECK(*forbidden == "Atlantis.PrototypeBridge.dll");
}

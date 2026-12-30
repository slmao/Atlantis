#include <atlantis/assert.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/log.h>
#include <atlantis/runtime/bootstrap_config.h>
#include <atlantis/runtime/exit_reason.h>
#include <atlantis/runtime/init_error.h>
#include <atlantis/runtime/runtime_application.h>
#include <atlantis/runtime/runtime_control_host.h>
#include <atlantis/shader_system/shader_manifest.h>

#include "benchmark_run.h"
#include "canary_run.h"
#include "gate_run.h"
#include "authoring_host.h"
#include "asset_host.h"
#include "asset_rebuild_host.h"
#include "cli.h"
#include "editor_attachment.h"
#include "renderdoc_capture.h"
#include "scene_save_as.h"
#include "vfx_preview_textures.h"

#include <atlantis/cli/script_runner.h>
#include <atlantis/connection/runtime_connection.h>
#include <atlantis/remote/remote_server.h>

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <iterator>
#include <memory>
#include <optional>
#include <sstream>
#include <string>
#include <utility>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#elif defined(__linux__)
#include <unistd.h>
#endif

// Plan 0013 Section D9: the four ATLANTIS_RUNTIME_* macros are supplied
// by src/runtime/CMakeLists.txt via target_compile_definitions(),
// themselves reusing the already-exported, absolute, configuration-
// independent ATLANTIS_minimal_mesh_SHADER_OUTPUT_DIR/
// ATLANTIS_minimal_cube_{ARTIFACT_PATH,METADATA_PATH} CMake variables --
// never a working-directory-relative path.
// Plan 0047 P15: the scenes are selected by catalog GUID --
// ATLANTIS_RUNTIME_ASSET_CATALOG_PATH names the one assembled build
// catalog, and each whitelist scene has an ATLANTIS_RUNTIME_<SCENE>_GUID
// generated from assets/asset_catalog.txt.

using atlantis::runtime::BootstrapConfig;
using atlantis::runtime::createRuntimeApplication;
using atlantis::runtime::RuntimeApplication;
using atlantis::runtime::RuntimeExitReason;
using atlantis::runtime::toProcessExitCode;
using atlantis::runtime::cli::CommandLineOutcome;
using atlantis::runtime::cli::CommandLineResult;
using atlantis::runtime::cli::parseCommandLine;
using atlantis::runtime::cli::SceneSelection;
using atlantis::runtime::cli::SceneWhitelistEntry;

namespace {

// The ATLANTIS_RUNTIME_*_GUID definitions are generated from the committed
// catalog source at configure time (Plan 0047 P15), so a malformed value is
// a build-system defect, not user input.
[[nodiscard]] atlantis::asset_system::AssetGuid guidFromDefinition(const char* text) {
  auto parsed = atlantis::asset_system::parseAssetGuid(text);
  ATLANTIS_CHECK_MSG(parsed.isOk(), "a generated ATLANTIS_RUNTIME_*_GUID compile definition is not a valid GUID");
  return parsed.value();
}

[[nodiscard]] std::filesystem::path utf8Path(const std::string& text) {
  return std::filesystem::path(std::u8string(text.begin(), text.end()));
}

// Detects sibling precompiled SDK root (<exe_dir>/../sdk_manifest.json) per Spec 0203 / ADR 0244.
[[nodiscard]] std::optional<std::filesystem::path> detectSiblingSdkRoot() {
#ifdef _WIN32
  std::wstring buf(MAX_PATH, L'\0');
  for (;;) {
    const DWORD len = GetModuleFileNameW(nullptr, buf.data(), static_cast<DWORD>(buf.size()));
    if (len == 0) return std::nullopt;
    if (len < buf.size() - 1) {
      buf.resize(len);
      break;
    }
    buf.resize(buf.size() * 2);
  }
  const std::filesystem::path sdkRoot = std::filesystem::path(buf).parent_path().parent_path();
  std::error_code ec;
  if (std::filesystem::is_regular_file(sdkRoot / "sdk_manifest.json", ec)) return sdkRoot;
#elif defined(__linux__)
  std::string buf(4096, '\0');
  const ssize_t len = ::readlink("/proc/self/exe", buf.data(), buf.size() - 1);
  if (len > 0) {
    buf.resize(static_cast<std::size_t>(len));
    const std::filesystem::path sdkRoot = std::filesystem::path(buf).parent_path().parent_path();
    std::error_code ec;
    if (std::filesystem::is_regular_file(sdkRoot / "sdk_manifest.json", ec)) return sdkRoot;
  }
#endif
  return std::nullopt;
}

#if defined(_MSC_VER)
__declspec(noinline)
#else
__attribute__((noinline))
#endif
// Keep RuntimeApplication's stack frame out of main() so --benchmark/--gate/--canary stay well within Windows' 1 MiB stack.
int runInteractiveRuntime(const CommandLineResult& cliResult, BootstrapConfig config,
                          std::unique_ptr<atlantis::runtime::AssetRebuildHost> rebuild,
                          std::optional<std::string> execScript);

}  // namespace

int main(int argc, char** argv) {
#ifdef ATLANTIS_OPAQUE_PROBE
  const std::string_view probeMode = argc > 1 ? argv[1] : "";
  if (probeMode != "--probe-forward" && probeMode != "--probe-deferred") {
    std::cerr << "atlantis_deferred_opaque_probe requires --probe-forward or --probe-deferred as its first argument\n";
    return toProcessExitCode(RuntimeExitReason::InitializationFailed);
  }
  argv[1] = argv[0];
  ++argv;
  --argc;
#endif
  // Plan 0032 M2: fixed order matches Spec 0032 Requirement 2 exactly --
  // also fixes --list-scenes' own output order (cli.cpp prints
  // whitelist order verbatim). Real, absolute, CMake-injected paths
  // only -- cli.h's own parseCommandLine() never reads a macro itself
  // (Requirement 5). All parsing/printing/exit happens strictly before
  // any BootstrapConfig field is populated or createRuntimeApplication()
  // is called.
  // Plan 0035 Milestone 5 (Spec 0035 Requirement 7): the 4th, additive
  // whitelist entry -- purely appended, no change to the existing three
  // entries' own behavior (Spec 0032's own established "closed
  // whitelist, additive-only" design).
  // Plan 0046 Milestone 3 (Spec 0046 Q7, ruling O1): the 5th entry,
  // `bistro`, exists only when the Bistro build step was declared (the
  // content present at configure time), and renders without the global
  // environment -- a night street lit by its own lights, not a studio IBL.
#if defined(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID)
  constexpr std::size_t kBuiltInScenes = 5;
#else
  constexpr std::size_t kBuiltInScenes = 4;
#endif
#if defined(ATLANTIS_RUNTIME_SAVED_SCENE_GUID)
  constexpr std::size_t kWhitelistSize = kBuiltInScenes + 1;
#else
  constexpr std::size_t kWhitelistSize = kBuiltInScenes;
#endif
  const std::array<SceneWhitelistEntry, kWhitelistSize> whitelist{{
      {"integrated_showcase_demo", SceneSelection{guidFromDefinition(ATLANTIS_RUNTIME_SCENE_GUID)}},
      {"ibl_material_demo", SceneSelection{guidFromDefinition(ATLANTIS_RUNTIME_IBL_MATERIAL_DEMO_SCENE_GUID)}},
      {"pbr_normal_map_demo", SceneSelection{guidFromDefinition(ATLANTIS_RUNTIME_PBR_NORMAL_MAP_DEMO_SCENE_GUID)}},
      {"pbr_materials_showcase",
       SceneSelection{guidFromDefinition(ATLANTIS_RUNTIME_PBR_MATERIALS_SHOWCASE_SCENE_GUID)}},
#if defined(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID)
      // The import root's GUID is the catalog's; the scene derives from it
      // (ADR-0097 D4, Plan 0047 P15).
      {"bistro",
       SceneSelection{atlantis::asset_system::deriveAssetGuid(guidFromDefinition(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID),
                                                              "scene"),
                      /*disableEnvironmentLight=*/true}},
#endif
#if defined(ATLANTIS_RUNTIME_SAVED_SCENE_GUID)
      {"saved_scene", SceneSelection{guidFromDefinition(ATLANTIS_RUNTIME_SAVED_SCENE_GUID)}},
#endif
  }};

  const CommandLineResult cliResult = parseCommandLine(argc, argv, whitelist);
  if (cliResult.outcome == CommandLineOutcome::PrintUsageAndExit) {
    std::cout << cliResult.message;
    return toProcessExitCode(RuntimeExitReason::Success);
  }
  if (cliResult.outcome == CommandLineOutcome::PrintErrorAndExit) {
    std::cerr << cliResult.message;
    return toProcessExitCode(RuntimeExitReason::InitializationFailed);
  }
#if defined(ATLANTIS_RUNTIME_SAVED_SCENE_GUID)
  if (cliResult.assetBuildProfile || cliResult.assetGeneration) {
    std::cerr << "atlantis_runtime: a saved-slot build cannot use an asset build profile or generation\n";
    return toProcessExitCode(RuntimeExitReason::InitializationFailed);
  }
#endif

  // Spec 0060 Correction 2026-10-15: `--canary` runs the gate's fixed GPU micro-workload on a headless
  // device; stdout carries the one document, so the log sink moves to stderr first.
  if (cliResult.canary.has_value()) {
    const atlantis::runtime::benchmark::StderrLogScope canaryLogs;
    return atlantis::runtime::canary::runCanary(*cliResult.canary);
  }

  // Plan 0060 M3 (ADR-0119 D5): `--gate` launches child --benchmark runs and judges them; it
  // renders nothing itself, so it is dispatched before any scene or device work. stdout is the
  // verdict only, so the log sink moves to stderr first.
  if (cliResult.gate.has_value()) {
    const atlantis::runtime::benchmark::StderrLogScope gateLogs;
    return atlantis::runtime::gate::runGate(*cliResult.gate);
  }

  // Spec 0059 / ADR-0117 D1: `--benchmark <scene>` measures a scene instead of
  // serving a client. A scene that is not on the whitelist (the Bistro entry
  // exists only with its fetched content) is an environment problem, not a typo.
  std::optional<atlantis::runtime::benchmark::StderrLogScope> benchmarkLogs;
  if (cliResult.benchmark.has_value()) benchmarkLogs.emplace();
  if (cliResult.benchmark.has_value() && !cliResult.benchmark->scene.has_value()) {
    std::cerr << "atlantis_runtime: --benchmark: scene '" << cliResult.benchmark->sceneName
              << "' is not available in this build (the bistro scene needs its content: run "
                 "tools/content/fetch_bistro.ps1 and re-configure)\n";
    return atlantis::runtime::benchmark::kExitEnvironment;
  }
  const SceneSelection& selection =
      cliResult.benchmark.has_value() ? *cliResult.benchmark->scene : *cliResult.selectedScene;

  // Spec 0054 ruling Q3 (Plan 0054 P7): an --exec script is read whole now,
  // before the window exists, so nothing reads input once frames run.
  std::optional<std::string> execScript;
  if (cliResult.execScript.has_value()) {
    const std::string& source = *cliResult.execScript;
    if (source == "-") {
      execScript.emplace(std::istreambuf_iterator<char>(std::cin), std::istreambuf_iterator<char>());
    } else {
      std::ifstream in(source, std::ios::binary);
      if (!in) {
        std::cerr << "atlantis_runtime: cannot read --exec script: " << source << "\n";
        return toProcessExitCode(RuntimeExitReason::InitializationFailed);
      }
      execScript.emplace(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
    }
  }

  atlantis::log::setMinLevel(atlantis::LogLevel::Info);
  ATLANTIS_LOG_INFO("Atlantis Runtime starting");

  const std::optional<std::filesystem::path> siblingSdk = detectSiblingSdkRoot();
  const auto resolveSdkOrFallback = [&](const std::string_view rel, const char* fallback) -> std::string {
    if (siblingSdk.has_value()) {
      const std::filesystem::path candidate = *siblingSdk / std::filesystem::path(rel);
      std::error_code ec;
      if (std::filesystem::is_regular_file(candidate, ec)) return candidate.generic_string();
    }
    return std::string(fallback);
  };

  BootstrapConfig config;
  config.shaderManifestPath = cliResult.shaderManifestPath.has_value()
                                  ? *cliResult.shaderManifestPath
                                  : resolveSdkOrFallback("shaders/shader_manifest.json",
                                                         ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH);
  config.renderPath = cliResult.renderPath;
  config.giQualityTier = cliResult.giQualityTier;
  config.giDebugView = cliResult.giDebugView.value_or(atlantis::runtime::GiDebugView::Off);
  if (cliResult.giQualityTier.has_value()) {
    const auto profile = atlantis::renderer::giQualityProfile(*cliResult.giQualityTier);
    config.diffuseGiMode = profile.diffuseMode;
    config.specularGiMode = profile.specularMode;
  } else {
    config.diffuseGiMode = cliResult.diffuseGiMode.value_or(atlantis::runtime::DiffuseGiMode::Legacy);
    config.specularGiMode = cliResult.specularGiMode.value_or(atlantis::runtime::SpecularGiMode::Off);
  }
#ifdef ATLANTIS_OPAQUE_PROBE
  config.probeDeferred = probeMode == "--probe-deferred";
  config.probeShaderDirectory = ATLANTIS_OPAQUE_PROBE_SHADER_DIR;
#endif
  config.applicationName = "Atlantis Runtime";
  config.assetArtifactPath = resolveSdkOrFallback("assets/minimal_cube.amesh", ATLANTIS_RUNTIME_ASSET_ARTIFACT_PATH);
  config.assetMetadataPath =
      resolveSdkOrFallback("assets/minimal_cube.amesh.meta", ATLANTIS_RUNTIME_ASSET_METADATA_PATH);
  // Plan 0032 M2 / Spec 0194 / ADR-0235 D1: catalog and scene selection from CLI.
  config.assetCatalogPath =
      cliResult.catalogPath.has_value() ? *cliResult.catalogPath : std::string(ATLANTIS_RUNTIME_ASSET_CATALOG_PATH);
  std::unique_ptr<atlantis::runtime::AssetRebuildHost> rebuild;
  if (cliResult.assetBuildProfile) {
    namespace ca = atlantis::connection::assets;
    const auto& profile = *cliResult.assetBuildProfile;
    auto opened = atlantis::runtime::AssetRebuildHost::open({
        utf8Path(profile), ATLANTIS_RUNTIME_ASSET_CATALOG_PATH,
        ATLANTIS_ASSET_BUILD_CMAKE, ATLANTIS_BUILD_TYPE,
        cliResult.assetGeneration ? std::optional{ca::GenerationId{*cliResult.assetGeneration}} : std::nullopt});
    if (opened.isErr()) {
      ATLANTIS_LOG_ERROR("assets: {}", opened.error());
      return toProcessExitCode(RuntimeExitReason::InitializationFailed);
    }
    rebuild = std::move(opened.value());
    config.assetCatalogPath = rebuild->catalogPath().generic_string();
  }
  config.sceneAsset = selection.sceneAsset;
  const std::string resolvedEnvArtifact =
      cliResult.defaultEnvironmentPath.has_value()
          ? *cliResult.defaultEnvironmentPath
          : resolveSdkOrFallback("assets/default_environment.aenv", ATLANTIS_RUNTIME_ENVIRONMENT_ARTIFACT_PATH);
  const std::string resolvedEnvMetadata =
      cliResult.defaultEnvironmentMetaPath.has_value()
          ? *cliResult.defaultEnvironmentMetaPath
          : resolveSdkOrFallback("assets/default_environment.aenv.meta", ATLANTIS_RUNTIME_ENVIRONMENT_METADATA_PATH);
  if (!selection.disableEnvironmentLight) {
    config.environmentArtifactPath = resolvedEnvArtifact;
    config.environmentMetadataPath = resolvedEnvMetadata;
  }
  config.previewStudioArtifactPath = resolvedEnvArtifact;
  config.previewStudioMetadataPath = resolvedEnvMetadata;
  config.enableValidationLayers = true;
  // Plan 0062 P5 (Spec 0062 ruling Q4, G-a): the editor's pick geometry, kept
  // only when an editor is hosted.
  config.retainPickGeometry = cliResult.editor;
  // Spec 0064 / ADR-0128 D2: a listening Runtime keeps it too, so remote
  // clients can ray-cast; --no-pick-geometry opts out.
  if (cliResult.listenPort.has_value()) config.retainPickGeometry = true;
  if (cliResult.noPickGeometry) config.retainPickGeometry = false;
  // Spec 0064 / ADR-0126 D1, D2: the Runtime's window as a child of a host's.
  config.parentWindow = cliResult.parentWindow;
  config.headless = cliResult.headless;
#if defined(__linux__) && !defined(__ANDROID__)
  // Stage 1 Linux builds are headless-only (Spec 0327 / ADR 0361 D4).
  if (cliResult.editor || cliResult.parentWindow.has_value()) {
    std::cerr << "atlantis_runtime: --editor and --parent-window are unsupported on Stage 1 headless Linux builds\n";
    return toProcessExitCode(RuntimeExitReason::InitializationFailed);
  }
  config.headless = true;
#endif

  // Spec 0059 / ADR-0117 D1: the benchmark owns its whole run, including the
  // application's creation, so it can set the window size before the window exists.
  if (cliResult.benchmark.has_value()) {
    return atlantis::runtime::benchmark::runBenchmark(*cliResult.benchmark, std::move(config));
  }
  return runInteractiveRuntime(cliResult, std::move(config), std::move(rebuild), std::move(execScript));
}

namespace {

int runInteractiveRuntime(const CommandLineResult& cliResult, BootstrapConfig config,
                          std::unique_ptr<atlantis::runtime::AssetRebuildHost> rebuild,
                          std::optional<std::string> execScript) {

  RuntimeApplication* application = nullptr;  // Preview callbacks run only after Runtime initialization.
  atlantis::runtime::AssetHost assets(config.assetCatalogPath, rebuild.get(),
      {.available = [&application] { return application->meshPreviewAvailable(); },
       .render = [&application, &config](const atlantis::asset_system::AssetGuid& guid,
                                atlantis::asset_system::StaticMeshAssetData mesh) {
         return application->previewMesh(config, guid, std::move(mesh));
       },
       .renderPair = [&application, &config](const atlantis::asset_system::AssetGuid& meshGuid,
                                    const atlantis::asset_system::AssetGuid& materialGuid,
                                    const atlantis::asset_system::StaticMeshAssetData& mesh,
                                    const atlantis::asset_system::MaterialAssetData& material,
                                    const atlantis::asset_system::TextureAssetData& texture,
                       const atlantis::asset_system::TextureAssetData* normal,
                       const atlantis::asset_system::TextureAssetData* emissive,
                       const atlantis::asset_system::TextureAssetData* packed,
                       const atlantis::asset_system::TextureAssetData* occlusion, bool studioIbl) {
         return application->previewMeshMaterial(config, meshGuid, materialGuid, mesh, material, texture, normal, emissive, packed, occlusion, studioIbl);
       }});
  if (cliResult.projectAssets &&
      atlantis::runtime::runningFromSceneDevelopmentBuild(ATLANTIS_RUNTIME_DEVELOPMENT_DIR)) {
    const std::filesystem::path projectRoot =
        cliResult.assetsRootPath.has_value() ? utf8Path(*cliResult.assetsRootPath)
                                             : std::filesystem::path(ATLANTIS_RUNTIME_ASSETS_SOURCE_DIR);
    assets.enableProjectReads(projectRoot);
  }
  config.assetCatalogSnapshot = assets.catalog();
  if (!config.assetCatalogSnapshot) {
    ATLANTIS_LOG_ERROR("Runtime cannot initialize without the shared asset catalog snapshot ({})",
                       config.assetCatalogPath);
    std::cerr << "atlantis_runtime: cannot load asset catalog: " << config.assetCatalogPath << "\n";
    return toProcessExitCode(RuntimeExitReason::InitializationFailed);
  }
  // Spec 0194 R1.3 / ADR-0235 D1: verify the requested scene GUID resolves to a
  // type=scene catalog record strictly before creating a window or Vulkan device.
  if (const auto* sceneRecord = config.assetCatalogSnapshot->find(config.sceneAsset);
      sceneRecord == nullptr || sceneRecord->type != atlantis::asset_system::CatalogAssetType::Scene) {
    const std::string guidText = atlantis::asset_system::toString(config.sceneAsset);
    ATLANTIS_LOG_ERROR("Runtime scene {} is not a scene record in catalog {}", guidText, config.assetCatalogPath);
    std::cerr << "atlantis_runtime: scene GUID " << guidText << " is not a scene record in catalog "
              << config.assetCatalogPath << "\n";
    return toProcessExitCode(RuntimeExitReason::InitializationFailed);
  }

  auto appResult = createRuntimeApplication(config);
  if (appResult.isErr()) {
    ATLANTIS_LOG_ERROR("createRuntimeApplication() failed: {}", atlantis::runtime::toString(appResult.error()));
    return toProcessExitCode(RuntimeExitReason::InitializationFailed);
  }
  RuntimeApplication app = std::move(appResult.value());
  application = &app;
  ATLANTIS_LOG_INFO("Runtime initialized");

  // Spec 0289 R4 / ADR 0326 D3: executable-private `--vfx-preview` live Vulkan preview or
  // deterministic multi-keyframe PNG capture mode (no remote server / authoring overhead).
  if (cliResult.vfxPreview.has_value()) {
    const auto& req = *cliResult.vfxPreview;
    std::ifstream in(utf8Path(req.avfxPath), std::ios::binary | std::ios::ate);
    if (!in) {
      std::cerr << "atlantis_runtime: --vfx-preview: cannot open file: " << req.avfxPath << "\n";
      (void)app.shutdown();
      return toProcessExitCode(RuntimeExitReason::InitializationFailed);
    }
    const std::streamsize fileSize = in.tellg();
    if (fileSize <= 0) {
      std::cerr << "atlantis_runtime: --vfx-preview: empty file: " << req.avfxPath << "\n";
      (void)app.shutdown();
      return toProcessExitCode(RuntimeExitReason::InitializationFailed);
    }
    in.seekg(0, std::ios::beg);
    std::vector<std::byte> avfxBytes(static_cast<std::size_t>(fileSize));
    if (!in.read(reinterpret_cast<char*>(avfxBytes.data()), fileSize)) {
      std::cerr << "atlantis_runtime: --vfx-preview: failed reading file: " << req.avfxPath << "\n";
      (void)app.shutdown();
      return toProcessExitCode(RuntimeExitReason::InitializationFailed);
    }
    auto decodedProgram = atlantis::asset_system::decodeVfxArtifact(avfxBytes);
    if (decodedProgram.isErr()) {
      std::cerr << "atlantis_runtime: --vfx-preview: invalid .avfx artifact ("
                << atlantis::asset_system::toString(decodedProgram.error()) << "): " << req.avfxPath << "\n";
      (void)app.shutdown();
      return toProcessExitCode(RuntimeExitReason::InitializationFailed);
    }
    const std::filesystem::path watchedAvfxPath = utf8Path(req.avfxPath);
    const std::string initialProgramId = decodedProgram.value().id;
    bool hasRibbonEmitter = std::any_of(
        decodedProgram.value().emitters.begin(), decodedProgram.value().emitters.end(),
        [](const auto& em) { return em.renderMode == atlantis::asset_system::VfxRenderMode::Ribbon; });

    // Spec 0318 R2 / ADR 0352: load optional executable-private `<avfxPath>.textures` sidecar,
    // upload RGBA8 textures into VfxHost, and rebind emitter slots before registering the program.
    std::vector<std::uint32_t> previewTextureHandles;
    const auto releaseAllPreviewTextures = [&](std::vector<std::uint32_t>& handles) {
      for (const std::uint32_t h : handles) {
        (void)app.releaseVfxTexture(h);
      }
      handles.clear();
    };
    const auto sidecarUpload = atlantis::runtime::uploadAndRebindPreviewTextures(
        app.vfxHost(), watchedAvfxPath, decodedProgram.value(), previewTextureHandles);
    if (sidecarUpload.isErr()) {
      std::cerr << "atlantis_runtime: --vfx-preview: invalid texture sidecar ("
                << atlantis::runtime::toString(sidecarUpload.error()) << "): "
                << atlantis::runtime::vfxPreviewTextureSidecarPath(watchedAvfxPath).generic_string() << "\n";
      (void)app.shutdown();
      return toProcessExitCode(RuntimeExitReason::InitializationFailed);
    }
    const std::size_t uploadedTextureCount = sidecarUpload.value();

    const auto programHandle = app.vfxHost().registerProgram(std::move(decodedProgram.value()));
    if (!programHandle.has_value()) {
      std::cerr << "atlantis_runtime: --vfx-preview: failed to register .avfx program\n";
      releaseAllPreviewTextures(previewTextureHandles);
      (void)app.shutdown();
      return toProcessExitCode(RuntimeExitReason::InitializationFailed);
    }

    const auto previewTransformForTick = [&](double elapsedSeconds) noexcept {
      atlantis::runtime::VfxTransform xf{};
      if (hasRibbonEmitter) {
        const float angle = static_cast<float>(elapsedSeconds) * 4.2f;
        xf.position = {std::cos(angle) * 1.4f, 1.4f + std::sin(angle * 0.5f) * 0.35f, std::sin(angle) * 1.4f};
      } else {
        xf.position = {0.0f, 1.0f, 0.0f};
      }
      xf.normal = {0.0f, 1.0f, 0.0f};
      xf.scale = 1.0f;
      return xf;
    };

    if (req.captureDir.has_value()) {
      const std::filesystem::path captureDir = utf8Path(*req.captureDir);
      std::error_code ec;
      std::filesystem::create_directories(captureDir, ec);
      if (ec) {
        std::cerr << "atlantis_runtime: --vfx-capture-dir: cannot create directory: " << *req.captureDir << "\n";
        (void)app.releaseVfxProgram(*programHandle);
        releaseAllPreviewTextures(previewTextureHandles);
        (void)app.shutdown();
        return toProcessExitCode(RuntimeExitReason::InitializationFailed);
      }

      const auto instanceHandle = app.vfxHost().playOneShot(
          *programHandle, previewTransformForTick(0.0), req.seed.value_or(0U), req.seed.has_value());
      if (!instanceHandle.has_value()) {
        std::cerr << "atlantis_runtime: --vfx-preview: failed to spawn preview instance\n";
        (void)app.releaseVfxProgram(*programHandle);
        releaseAllPreviewTextures(previewTextureHandles);
        (void)app.shutdown();
        return toProcessExitCode(RuntimeExitReason::InitializationFailed);
      }

      struct CaptureRecord {
        std::uint32_t tick = 0U;
        std::string file;
        std::uint32_t width = 0U;
        std::uint32_t height = 0U;
        std::uint32_t liveParticles = 0U;
        std::uint32_t cpuLiveParticles = 0U;
        std::uint32_t gpuEstimatedLiveParticles = 0U;
        std::uint32_t liveRibbonPoints = 0U;
        std::uint32_t visibleParticles = 0U;
        std::uint64_t subEmitterSpawns = 0U;
        std::uint64_t spawnRejected = 0U;
      };
      std::vector<CaptureRecord> records;
      records.reserve(req.captureTicks.size());

      std::uint64_t stepsApplied = 0U;
      bool captureOk = true;
      for (const std::uint32_t targetTick : req.captureTicks) {
        const std::uint64_t targetSteps = static_cast<std::uint64_t>(targetTick) + 1ULL;
        while (stepsApplied < targetSteps) {
          if (hasRibbonEmitter) {
            (void)app.vfxHost().setTransform(*instanceHandle,
                                             previewTransformForTick(static_cast<double>(stepsApplied) / 60.0));
          }
          app.vfxHost().stepExactTicks(1U);
          ++stepsApplied;
          if (!app.shouldContinue()) {
            captureOk = false;
            break;
          }
          // Spec 0302 R6 / ADR 0337 D5: advance one rendered frame per discrete 60 Hz tick so GPU
          // compute simulation always uses dt = 1/60 s (<= 0.02 s) regardless of capture tick list.
          app.runFrame();
        }
        if (!captureOk) {
          break;
        }
        std::ostringstream name;
        name << "tick_" << std::setw(4) << std::setfill('0') << targetTick << ".png";
        const std::filesystem::path pngPath = captureDir / name.str();
        const auto cap = app.captureImage(pngPath.generic_string());
        if (cap.isErr()) {
          std::cerr << "atlantis_runtime: --vfx-preview: captureImage failed at tick " << targetTick << "\n";
          captureOk = false;
          break;
        }
        const auto st = app.vfxHost().stats();
        records.push_back(CaptureRecord{
            .tick = targetTick,
            .file = name.str(),
            .width = cap.value().width,
            .height = cap.value().height,
            .liveParticles = st.liveParticles,
            .cpuLiveParticles = st.cpuLiveParticles,
            .gpuEstimatedLiveParticles = st.gpuEstimatedLiveParticles,
            .liveRibbonPoints = st.liveRibbonPoints,
            .visibleParticles = st.visibleParticles,
            .subEmitterSpawns = st.subEmitterSpawns,
            .spawnRejected = st.spawnRejected,
        });
      }

      const auto finalStats = app.vfxHost().stats();
      const auto jsonEscape = [](std::string_view s) {
        std::string out;
        out.reserve(s.size() + 8U);
        for (char c : s) {
          if (c == '\\') out += "\\\\";
          else if (c == '"') out += "\\\"";
          else out.push_back(c);
        }
        return out;
      };
      if (captureOk) {
        std::ofstream report(captureDir / "vfx_preview_report.json", std::ios::binary | std::ios::trunc);
        if (!report) {
          captureOk = false;
        } else {
          report << "{\n"
                 << "  \"schema\": \"atlantis.vfx_preview_report/1\",\n"
                 << "  \"stepMode\": \"per_tick_replay\",\n"
                 << "  \"programId\": \"" << jsonEscape(initialProgramId) << "\",\n"
                 << "  \"avfxPath\": \"" << jsonEscape(req.avfxPath) << "\",\n"
                 << "  \"uploadedTextures\": " << uploadedTextureCount << ",\n"
                 << "  \"peakLiveParticles\": " << finalStats.peakLiveParticles << ",\n"
                 << "  \"subEmitterSpawns\": " << finalStats.subEmitterSpawns << ",\n"
                 << "  \"spawnRejected\": " << finalStats.spawnRejected << ",\n"
                 << "  \"captures\": [\n";
          for (std::size_t i = 0; i < records.size(); ++i) {
            const auto& r = records[i];
            report << "    {\"tick\": " << r.tick << ", \"file\": \"" << jsonEscape(r.file) << "\", \"width\": "
                   << r.width << ", \"height\": " << r.height << ", \"liveParticles\": " << r.liveParticles
                   << ", \"cpuLiveParticles\": " << r.cpuLiveParticles
                   << ", \"gpuEstimatedLiveParticles\": " << r.gpuEstimatedLiveParticles
                   << ", \"liveRibbonPoints\": " << r.liveRibbonPoints
                   << ", \"visibleParticles\": " << r.visibleParticles
                   << ", \"subEmitterSpawns\": " << r.subEmitterSpawns
                   << ", \"spawnRejected\": " << r.spawnRejected << "}"
                   << (i + 1U < records.size() ? "," : "") << "\n";
          }
          report << "  ]\n}\n";
        }
      }

      (void)app.releaseVfxProgram(*programHandle);
      releaseAllPreviewTextures(previewTextureHandles);
      const RuntimeExitReason reason = app.shutdown();
      return captureOk ? toProcessExitCode(reason) : toProcessExitCode(RuntimeExitReason::InitializationFailed);
    }

    // Interactive live Vulkan preview loop until user closes the window.
    // Spec 0292 R1 + Spec 0318 R2: Polls the .avfx file every 250 ms and atomically hot-reloads
    // both the compiled .avfx program and its sibling `<avfxPath>.textures` sidecar (rolling back on error).
    const auto instanceHandle = app.vfxHost().playLooping(
        *programHandle, previewTransformForTick(0.0), req.seed.value_or(0U), req.seed.has_value());
    if (!instanceHandle.has_value()) {
      std::cerr << "atlantis_runtime: --vfx-preview: failed to spawn looping preview instance\n";
      (void)app.releaseVfxProgram(*programHandle);
      releaseAllPreviewTextures(previewTextureHandles);
      (void)app.shutdown();
      return toProcessExitCode(RuntimeExitReason::InitializationFailed);
    }
    std::error_code watchEc;
    auto lastWriteTime = std::filesystem::last_write_time(watchedAvfxPath, watchEc);
    std::uintmax_t lastFileSize = std::filesystem::file_size(watchedAvfxPath, watchEc);
    auto lastWatchPoll = std::chrono::steady_clock::now();
    auto lastTime = lastWatchPoll;
    double elapsedSec = 0.0;
    while (app.shouldContinue()) {
      const auto now = std::chrono::steady_clock::now();
      const double dt = std::clamp(std::chrono::duration<double>(now - lastTime).count(), 0.0, 0.1);
      lastTime = now;
      elapsedSec += dt;

      if (now - lastWatchPoll >= std::chrono::milliseconds(250)) {
        lastWatchPoll = now;
        std::error_code pollEc;
        const auto curWriteTime = std::filesystem::last_write_time(watchedAvfxPath, pollEc);
        const auto curFileSize = pollEc ? 0U : std::filesystem::file_size(watchedAvfxPath, pollEc);
        if (!pollEc && curFileSize > 0U && curFileSize <= (64ULL * 1024ULL * 1024ULL) &&
            (curWriteTime != lastWriteTime || curFileSize != lastFileSize)) {
          std::ifstream reloadIn(watchedAvfxPath, std::ios::binary | std::ios::ate);
          if (reloadIn) {
            const std::streamsize reloadBytesLen = reloadIn.tellg();
            if (reloadBytesLen > 0) {
              reloadIn.seekg(0, std::ios::beg);
              std::vector<std::byte> reloadBytes(static_cast<std::size_t>(reloadBytesLen));
              if (reloadIn.read(reinterpret_cast<char*>(reloadBytes.data()), reloadBytesLen)) {
                lastWriteTime = curWriteTime;
                lastFileSize = curFileSize;
                auto previewDecoded = atlantis::asset_system::decodeVfxArtifact(reloadBytes);
                bool reloadOk = false;
                std::string reloadedId;
                std::size_t reloadedEmitters = 0U;
                std::size_t reloadedTextures = 0U;
                if (previewDecoded.isOk()) {
                  reloadedId = previewDecoded.value().id;
                  reloadedEmitters = previewDecoded.value().emitters.size();
                  const bool nextHasRibbon = std::any_of(
                      previewDecoded.value().emitters.begin(), previewDecoded.value().emitters.end(),
                      [](const auto& em) { return em.renderMode == atlantis::asset_system::VfxRenderMode::Ribbon; });
                  std::vector<std::uint32_t> nextTextureHandles;
                  const auto nextUpload = atlantis::runtime::uploadAndRebindPreviewTextures(
                      app.vfxHost(), watchedAvfxPath, previewDecoded.value(), nextTextureHandles);
                  if (nextUpload.isOk()) {
                    reloadedTextures = nextUpload.value();
                    if (app.vfxHost().reloadProgram(*programHandle, std::move(previewDecoded.value()))) {
                      releaseAllPreviewTextures(previewTextureHandles);
                      previewTextureHandles = std::move(nextTextureHandles);
                      hasRibbonEmitter = nextHasRibbon;
                      elapsedSec = 0.0;
                      (void)app.vfxHost().setTransform(*instanceHandle, previewTransformForTick(0.0));
                      reloadOk = true;
                    } else {
                      releaseAllPreviewTextures(nextTextureHandles);
                    }
                  }
                }
                if (reloadOk) {
                  std::cerr << "atlantis_runtime: --vfx-preview: hot-reloaded " << req.avfxPath
                            << " (program=" << reloadedId << ", emitters=" << reloadedEmitters
                            << ", textures=" << reloadedTextures << ")\n";
                } else {
                  std::cerr << "atlantis_runtime: --vfx-preview: ignored invalid hot-reload of " << req.avfxPath
                            << " (retaining last valid program)\n";
                }
              }
            }
          }
        }
      }

      if (hasRibbonEmitter) {
        (void)app.vfxHost().setTransform(*instanceHandle, previewTransformForTick(elapsedSec));
      }
      static_cast<void>(app.vfxHost().stepFixedSeconds(dt));
      app.runFrame();
    }
    (void)app.releaseVfxProgram(*programHandle);
    releaseAllPreviewTextures(previewTextureHandles);
    const RuntimeExitReason reason = app.shutdown();
    return toProcessExitCode(reason);
  }

  // Plan 0065 P5 (ADR-0129 D2, D3) / Spec 0194 R1.4 (ADR-0235 D2): the
  // authoring session's host. External `--catalog` runs are read-only by
  // default unless paired `--catalog-source` + `--assets-root` are provided,
  // never falling back to this build's compiled-in source paths.
  atlantis::runtime::AuthoringSources authoringSources;
  authoringSources.cookedCatalog = utf8Path(config.assetCatalogPath);
  authoringSources.assets = &assets;
  if (cliResult.catalogPath.has_value()) {
    if (cliResult.catalogSourcePath.has_value() && cliResult.assetsRootPath.has_value()) {
      authoringSources.enabled = true;
      authoringSources.allowSceneSaveAs = cliResult.allowSceneSaveAs;
      authoringSources.allowPrefabRegistration = cliResult.allowPrefabRegistration;
      authoringSources.catalogSource = utf8Path(*cliResult.catalogSourcePath);
      authoringSources.roots.assetsRoot = utf8Path(*cliResult.assetsRootPath);
    } else {
      authoringSources.enabled = false;
    }
  } else {
    authoringSources.enabled = true;
    authoringSources.allowSceneSaveAs = cliResult.allowSceneSaveAs;
    authoringSources.allowPrefabRegistration = cliResult.allowPrefabRegistration;
    authoringSources.catalogSource = ATLANTIS_RUNTIME_CATALOG_SOURCE_PATH;
    if (rebuild) {
      if (auto source = rebuild->generationCatalogSource(); !source.empty())
        authoringSources.catalogSource = std::move(source);
    }
    authoringSources.roots.assetsRoot = ATLANTIS_RUNTIME_ASSETS_SOURCE_DIR;
#if defined(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID) && defined(ATLANTIS_RUNTIME_BISTRO_SCENE_SOURCE)
    if (const auto bistroImport = atlantis::asset_system::parseAssetGuid(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID);
        bistroImport.isOk()) {
      authoringSources.roots.imports.push_back(
          {bistroImport.value(), atlantis::asset_system::deriveAssetGuid(bistroImport.value(), "scene"),
           cliResult.assetGeneration ? rebuild->importedSource(bistroImport.value())
                                     : std::filesystem::path(ATLANTIS_RUNTIME_BISTRO_SCENE_SOURCE)});
    }
#endif
  }
  atlantis::runtime::AuthoringHost authoring(app, std::move(authoringSources));
  std::unique_ptr<atlantis::connection::AssetConnection> execAssets;
  std::unique_ptr<atlantis::connection::AuthoringConnection> execAuthoring;  // the --exec client's, when it asks

  // Spec 0054 R9 (ruling Q3, H-a; Plan 0054 P7): with --exec, a CLI client on
  // a connection to this application runs one script line after each frame,
  // on this thread -- runFrame() itself is unchanged. Declared after `app`
  // (connection, then runner) so both are destroyed before it.
  std::unique_ptr<atlantis::connection::RuntimeConnection> connection;
  std::optional<atlantis::cli::ScriptRunner> runner;
  if (execScript.has_value()) {
    connection = app.openConnection();
    runner.emplace(*connection, atlantis::cli::splitLines(*execScript), std::cout);
    runner->setAssets([&assets, &execAssets]() {
      if (!execAssets) execAssets = assets.connect();
      return execAssets.get();
    });
    runner->setAuthoring([&authoring, &execAuthoring]() -> atlantis::connection::AuthoringConnection* {
      if (!execAuthoring) execAuthoring = authoring.connect();
      return execAuthoring.get();
    });
  }

  // Spec 0055 R1/R2 (Plan 0055 P3, P4, P11; ADR-0106 D1): with --listen, a
  // RemoteServer on 127.0.0.1 is polled once after each frame, on this thread;
  // each attached client gets its own connection to this application. The
  // session file tells clients the port and token. Without --listen no socket
  // exists. The RuntimeControl (pause, step, capture, diagnostics) exists only
  // with the server: it decides before each frame whether the frame applies
  // commands, and completes steps after it. Declared after `app` (control,
  // then server) so the server goes first, then the control, then the app.
  atlantis::runtime::RenderDocBridge renderDoc;
  renderDoc.initializeAfterVulkanInit();

  std::unique_ptr<atlantis::runtime::RuntimeControlHost> control;
  std::unique_ptr<atlantis::remote::RemoteServer> server;
  std::filesystem::path sessionPath;
  // Spec 0056 ruling Q2/Q8 (Plan 0056 P10, J9): the editor drives the same
  // RuntimeControl a --listen client does -- one host, shared when both are
  // given.
  if (cliResult.listenPort.has_value() || cliResult.editor) {
    auto target = atlantis::runtime::RuntimeControlHost::forApplication(app);
    target.renderDocAttached = [&renderDoc] { return renderDoc.available(); };
    target.beginRenderDocCapture = [&renderDoc, &app](const atlantis::connection::RenderDocCaptureRequest& request) {
      using E = atlantis::connection::RenderDocCaptureError;
      using R = atlantis::Result<std::monostate, E>;
      if (!app.windowHandle().has_value()) return R::Err(E::NotRendering);
      return renderDoc.beginFrameCapture(request);
    };
    target.endRenderDocCapture = [&renderDoc] { return renderDoc.endFrameCapture(); };
    target.discardRenderDocCapture = [&renderDoc] { renderDoc.discardFrameCapture(); };
    target.playtestView = [&app, &authoring](const atlantis::connection::PlaytestRequest& request,
                                           std::uint64_t owner) {
      namespace ac = atlantis::connection::authoring;
      using E = atlantis::connection::PlaytestError;
      using R = atlantis::connection::PlaytestResult;
      if (const auto* begin = std::get_if<atlantis::connection::PlaytestBegin>(&request)) {
        auto* session = authoring.session();
        if (!session || !session->document()) return R::Err(E::Unavailable);
        const auto client = session->connect();
        const auto document = client->documentState();
        const auto apply = client->applyStatus(std::nullopt);
        if (document.isErr() || !document.value() || document.value()->provenance != ac::Provenance::HandAuthored)
          return R::Err(E::Unavailable);
        if (document.value()->token != begin->document || apply.isErr() || !apply.value().projection ||
            (apply.value().request && apply.value().request->state != ac::ApplyState::Applied) ||
            apply.value().projection->generation != begin->generation ||
            apply.value().projection->receipt.id != begin->apply ||
            apply.value().projection->receipt.documentRevision != begin->document.documentRevision)
          return R::Err(E::StaleProjection);
      }
      return app.playtestView(request, owner);
    };
    target.pickMaterialBinding = [&app, &assets](const atlantis::connection::MaterialBindingPickRequest& request) {
      const auto catalog = assets.catalog();
      return app.pickMaterialBinding(request, catalog.get());
    };
    target.captureRenderLook = [&app, &authoring, &config](const atlantis::connection::RenderLookCaptureRequest& request) {
      namespace ac = atlantis::connection::authoring;
      using E = atlantis::connection::RenderLookCaptureError;
      using R = atlantis::connection::RenderLookCaptureResult;
      if (!request.extent.valid()) return R::Err(E::InvalidRequest);
      auto* session = authoring.session();
      if (!session) return R::Err(E::Unavailable);
      const auto failure = [](ac::Error error) {
        if (error == ac::Error::RenderLookStaleDocument) return E::StaleProjection;
        if (error == ac::Error::RenderLookTargetChanged) return E::TargetChanged;
        if (error == ac::Error::NoDocument) return E::Unavailable;
        return E::InvalidRequest;
      };
      auto a = session->cookRenderLook(request.document, request.apply, request.generation, request.basis, request.looks[0]);
      if (a.isErr()) return R::Err(failure(a.error()));
      auto b = session->cookRenderLook(request.document, request.apply, request.generation, request.basis, request.looks[1]);
      if (b.isErr()) return R::Err(failure(b.error()));
      return app.captureRenderLook(request, {std::move(a.value()), std::move(b.value())}, config);
    };
    target.captureDirectionalShadowDiagnostic = [&app, &authoring, &config](
        const atlantis::connection::DirectionalShadowDiagnosticRequest& request) {
      namespace ac = atlantis::connection::authoring;
      using E = atlantis::connection::RenderLookCaptureError;
      using R = atlantis::connection::DirectionalShadowDiagnosticResult;
      if (!request.extent.valid()) return R::Err(E::InvalidRequest);
      auto* session = authoring.session();
      if (!session || !session->document()) return R::Err(E::Unavailable);
      const auto client = session->connect();
      const auto document = client->documentState();
      const auto apply = client->applyStatus(std::nullopt);
      if (document.isErr() || !document.value() || document.value()->provenance != ac::Provenance::HandAuthored)
        return R::Err(E::Unavailable);
      if (document.value()->token != request.document || apply.isErr() || !apply.value().projection ||
          (apply.value().request && apply.value().request->state != ac::ApplyState::Applied) ||
          apply.value().projection->generation != request.generation ||
          apply.value().projection->receipt.id != request.apply ||
          apply.value().projection->receipt.documentRevision != request.document.documentRevision)
        return R::Err(E::StaleProjection);
      const auto activeCamera = session->document()->activeCamera;
      if (!activeCamera) return R::Err(E::Unavailable);
      return app.captureDirectionalShadowDiagnostic(request, *activeCamera, config);
    };
    const auto shaderManifestRes = atlantis::shader_system::loadShaderManifest(config.shaderManifestPath);
    const auto shaderDirFor = [&](std::string_view id) -> std::string {
      if (shaderManifestRes.isErr()) return {};
      if (const auto frag = shaderManifestRes.value().resolveFragmentSpirv(id)) {
        return frag->parent_path().generic_string();
      }
      return {};
    };
    const auto reviewDiagnosticProjection = [&authoring](const auto& request)
        -> std::optional<atlantis::connection::RenderLookCaptureError> {
      namespace ac = atlantis::connection::authoring;
      using E = atlantis::connection::RenderLookCaptureError;
      if (!request.extent.valid()) return E::InvalidRequest;
      auto* session = authoring.session();
      if (!session || !session->document()) return E::Unavailable;
      const auto client = session->connect();
      const auto document = client->documentState();
      const auto apply = client->applyStatus(std::nullopt);
      if (document.isErr() || !document.value() || document.value()->provenance != ac::Provenance::HandAuthored)
        return E::Unavailable;
      if (document.value()->token != request.document || apply.isErr() || !apply.value().projection ||
          (apply.value().request && apply.value().request->state != ac::ApplyState::Applied) ||
          apply.value().projection->generation != request.generation ||
          apply.value().projection->receipt.id != request.apply ||
          apply.value().projection->receipt.documentRevision != request.document.documentRevision)
        return E::StaleProjection;
      return {};
    };
    const auto reviewDiagnostic = [&authoring, reviewDiagnosticProjection](const auto& request)
        -> std::optional<atlantis::connection::RenderLookCaptureError> {
      using E = atlantis::connection::RenderLookCaptureError;
      if (const auto error = reviewDiagnosticProjection(request)) return error;
      const auto& nodes = authoring.session()->document()->nodes;
      const auto found = std::ranges::find(nodes, request.target.entity, &atlantis::asset_system::scene::AuthoringNode::guid);
      if (found == nodes.end() || !found->renderable || found->renderable->meshAsset != request.target.mesh ||
          found->renderable->materialAsset != request.target.material) return E::TargetChanged;
      return {};
    };
    if (const auto baseColorDir = shaderDirFor("diagnostic/base_color"); !baseColorDir.empty()) {
      target.captureMaterialDiagnostic = [&app, &assets, &config, reviewDiagnostic, baseColorDir](
          const atlantis::connection::MaterialDiagnosticRequest& request) {
        using R = atlantis::connection::MaterialDiagnosticResult;
        if (const auto error = reviewDiagnostic(request)) return R::Err(*error);
        const auto catalog = assets.catalog();
        if (!catalog) return R::Err(atlantis::connection::RenderLookCaptureError::Unavailable);
        return app.captureMaterialDiagnostic(request, *catalog, config, baseColorDir);
      };
    }
    if (const auto normalRoughnessDir = shaderDirFor("diagnostic/normal_roughness/shading_normal");
        !normalRoughnessDir.empty()) {
      target.captureNormalRoughnessDiagnostic = [&app, &assets, &config, reviewDiagnostic, normalRoughnessDir](
          const atlantis::connection::NormalRoughnessDiagnosticRequest& request) {
        using R = atlantis::connection::NormalRoughnessDiagnosticResult;
        if (const auto error = reviewDiagnostic(request)) return R::Err(*error);
        const auto catalog = assets.catalog();
        if (!catalog) return R::Err(atlantis::connection::RenderLookCaptureError::Unavailable);
        return app.captureNormalRoughnessDiagnostic(request, *catalog, config, normalRoughnessDir);
      };
    }
    if (const auto metallicEnvDir = shaderDirFor("diagnostic/metallic"); !metallicEnvDir.empty()) {
      target.captureMetallicEnvironmentDiagnostic = [&app, &assets, &config, reviewDiagnostic, metallicEnvDir](
          const atlantis::connection::MetallicEnvironmentDiagnosticRequest& request) {
        using R = atlantis::connection::MetallicEnvironmentDiagnosticResult;
        if (const auto error = reviewDiagnostic(request)) return R::Err(*error);
        const auto catalog = assets.catalog();
        if (!catalog) return R::Err(atlantis::connection::RenderLookCaptureError::Unavailable);
        return app.captureMetallicEnvironmentDiagnostic(request, *catalog, config, metallicEnvDir);
      };
    }
    if (const auto glassDir = shaderDirFor("diagnostic/glass_opacity"); !glassDir.empty()) {
      target.pickGlassMaterialBinding = [&app, &assets, &authoring, reviewDiagnosticProjection](
          const atlantis::connection::GlassObservation& observation) {
        namespace c = atlantis::connection;
        using R = c::GlassBindingPickResult;
        using E = c::MaterialBindingPickError;
        if (!observation.valid()) return R::Err(E::InvalidRequest);
        if (const auto error = reviewDiagnosticProjection(observation))
          return R::Err(*error == c::RenderLookCaptureError::StaleProjection ? E::StaleGeneration : E::Unavailable);
        const auto catalog = assets.catalog();
        if (!catalog) return R::Err(E::Unavailable);
        auto pick = app.pickGlassMaterialBinding(observation, *catalog);
        if (pick.isErr()) return pick;
        const auto& binding = pick.value().target;
        const auto& nodes = authoring.session()->document()->nodes;
        const auto found = std::ranges::find(nodes, binding.entity, &atlantis::asset_system::scene::AuthoringNode::guid);
        if (found == nodes.end() || !found->renderable || found->renderable->meshAsset != binding.mesh ||
            found->renderable->materialAsset != binding.material) return R::Err(E::UnsupportedBinding);
        return pick;
      };
      target.captureGlassDiagnostic = [&app, &assets, &config, &authoring, reviewDiagnosticProjection, glassDir](
          const atlantis::connection::GlassDiagnosticRequest& request) {
        namespace c = atlantis::connection;
        using R = c::GlassDiagnosticResult;
        using E = c::RenderLookCaptureError;
        if (const auto error = reviewDiagnosticProjection(request.observation)) return R::Err(*error);
        const auto& nodes = authoring.session()->document()->nodes;
        const auto& binding = request.target;
        const auto found = std::ranges::find(nodes, binding.entity, &atlantis::asset_system::scene::AuthoringNode::guid);
        if (found == nodes.end() || !found->renderable || found->renderable->meshAsset != binding.mesh ||
            found->renderable->materialAsset != binding.material) return R::Err(E::TargetChanged);
        const auto catalog = assets.catalog();
        if (!catalog) return R::Err(E::Unavailable);
        return app.captureGlassDiagnostic(request, *catalog, config, glassDir);
      };
    }
    control = std::make_unique<atlantis::runtime::RuntimeControlHost>(
        std::move(target), atlantis::runtime::RuntimeControlHost::Options{});
    // Plan 0066 P4 (ADR-0132 D4; J11): a served RuntimeControl can set a
    // Viewport overlay; its shaders load only when one first arrives.
    app.enableViewportOverlay(atlantis::runtime::ViewportOverlayShaderPaths{
        shaderDirFor("viewport_overlay"), shaderDirFor("selection_mask"), shaderDirFor("selection_outline")});
  }
  if (cliResult.listenPort.has_value()) {
    auto listening = atlantis::remote::RemoteServer::listen(*cliResult.listenPort, atlantis::remote::generateToken(),
                                                            app.sceneGuid(), [&app] { return app.openConnection(); },
                                                            control.get());
    if (listening.isErr()) {
      ATLANTIS_LOG_ERROR("--listen {}: {}", *cliResult.listenPort, atlantis::remote::toString(listening.error()));
      (void)app.shutdown();
      return toProcessExitCode(RuntimeExitReason::InitializationFailed);
    }
    server = std::move(listening.value());
    server->serveAssets([&assets] { return assets.connect(); });
    if (authoring.enabled()) {
      server->serveAuthoring([&authoring] { return authoring.connect(); });  // Plan 0065 P5 / Spec 0194 R1.4
    }
    sessionPath = cliResult.sessionFile.has_value() ? std::filesystem::path(*cliResult.sessionFile)
                                                    : atlantis::remote::defaultSessionPath();
    // Spec 0064 / ADR-0126 D3: in child-window mode the session file names
    // the child window, which exists once the first frame has seen it -- so
    // the file is written after that frame (below) instead of here.
    if (!cliResult.parentWindow.has_value()) {
      const atlantis::remote::SessionInfo session = server->session();
      if (atlantis::remote::writeSessionFile(sessionPath, session).isErr()) {
        ATLANTIS_LOG_ERROR("cannot write the session file {}", sessionPath.string());
        (void)app.shutdown();
        return toProcessExitCode(RuntimeExitReason::InitializationFailed);
      }
      ATLANTIS_LOG_INFO("Listening on 127.0.0.1:{} (session file {})", session.port, sessionPath.string());
    }
  }
  bool sessionPending = server != nullptr && cliResult.parentWindow.has_value();

  // Spec 0056 R1/R4 (Plan 0056 P6, P10; ADR-0108 D1): with --editor, Atlantis
  // Editor is an ordinary client on its own connection, attached to the frame
  // as its overlay; its UI frame runs between Runtime frames (J3), after the
  // server's, so both see the same between-frames World. Declared after the
  // control (it borrows it) and detached before it is destroyed.
  std::unique_ptr<atlantis::runtime::EditorAttachment> editor;
  if (cliResult.editor) {
    editor = std::make_unique<atlantis::runtime::EditorAttachment>(app, *control);
    const auto editorManifest = atlantis::shader_system::loadShaderManifest(config.shaderManifestPath);
    const auto editorVertex =
        editorManifest.isOk() ? editorManifest.value().resolveVertexSpirv("editor_ui") : std::nullopt;
    const auto editorFragment =
        editorManifest.isOk() ? editorManifest.value().resolveFragmentSpirv("editor_ui") : std::nullopt;
    const std::string vertexPath = editorVertex ? editorVertex->generic_string() : std::string{};
    const std::string fragmentPath = editorFragment ? editorFragment->generic_string() : std::string{};
    auto attached = app.attachOverlay(*editor, atlantis::runtime::OverlayShaderPaths{vertexPath, fragmentPath});
    if (attached.isErr()) {
      ATLANTIS_LOG_ERROR("--editor: {}", atlantis::runtime::toString(attached.error()));
      editor.reset();
      (void)app.shutdown();
      return toProcessExitCode(RuntimeExitReason::InitializationFailed);
    }
    ATLANTIS_LOG_INFO("Editor attached");
  }

  while (app.shouldContinue()) {
    if (control) control->beforeFrame();
    app.runFrame();
    if (control) control->afterFrame();
    authoring.afterFrame();  // Plan 0065 P5: a swapped reload reaches its subscribers before the clients run
    if (sessionPending && app.windowHandle().has_value()) {
      atlantis::remote::SessionInfo session = server->session();
      session.window = static_cast<std::uint64_t>(reinterpret_cast<std::uintptr_t>(app.windowHandle()->value0));
      if (atlantis::remote::writeSessionFile(sessionPath, session).isErr()) {
        ATLANTIS_LOG_ERROR("cannot write the session file {}", sessionPath.string());
        break;
      }
      ATLANTIS_LOG_INFO("Listening on 127.0.0.1:{} (session file {}, window {})", session.port, sessionPath.string(),
                        *session.window);
      sessionPending = false;
    }
    if (server || runner) {
      assets.beginServiceInterval();
      if (server) server->poll();
      if (runner) runner->step();
    }
    if (editor) editor->update();
  }

  if (rebuild) rebuild->stop();
  app.stopSceneReloads();
  authoring.afterFrame();
  if (editor) {
    app.detachOverlay();
    editor.reset();  // its connection closes before the application shuts down
  }

  if (server) {
    server.reset();  // closes every client connection before the application shuts down
    atlantis::remote::removeSessionFile(sessionPath);
  }
  control.reset();  // fails any step still waiting; restores the default log sink
  const RuntimeExitReason reason = app.shutdown();
  ATLANTIS_LOG_INFO("Atlantis Runtime finished");
  return toProcessExitCode(reason);
}

}  // namespace

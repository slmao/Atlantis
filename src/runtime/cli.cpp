#include "cli.h"

#include <atlantis/assert.h>

#include <algorithm>
#include <charconv>

namespace atlantis::runtime::cli {

namespace {

// Verbatim from Spec 0032's own already-approved "CLI surface" text
// (Proposed Design) -- both --help's own message and every error
// message's own trailing usage block reuse this one constant.
constexpr std::string_view kUsageText =
    "usage: atlantis_runtime [--scene <name>] [--exec <script|->] [--listen <port> [--session-file <path>]] "
    "[--editor] [--headless]\n"
    "                        [--parent-window <handle>] [--no-pick-geometry]\n"
    "                        [--asset-build-profile <file> [--asset-generation <guid>]] [--allow-scene-save-as]\n"
    "                        [--allow-prefab-registration] [--project-assets]\n"
    "       atlantis_runtime [--catalog <path>] --scene-guid <guid> [--catalog-source <path> --assets-root <dir>]\n"
    "                        [--shader-manifest <path>] [scene options above]\n"
    "       atlantis_runtime --list-scenes\n"
    "       atlantis_runtime --help\n"
    "       scene and benchmark modes accept --render-path forward|deferred [--diffuse-gi legacy|probe-world|probe-hybrid|probe-surfel]\n"
    "                                       [--specular-gi off|hybrid] [--gi-quality off|low|medium|high]\n"
    "                                       [--gi-debug-view off|diffuse-gi|world-weight|surfel-weight|surfel-gi|cascade|far-field|surfel-ao|specular-gi|specular-weight|specular-hit]\n"
    "       atlantis_runtime --benchmark <scene> [--warmup <n>] [--frames <n>] [--resolution <W>x<H>]\n"
    "                        [--variant <v>] [--json] [--output <path>] [--baseline <path>] [--series]\n"
    "                        [--gpu-timing=on|off] [--warmup-seconds <s>] [--pin-process on|off]\n"
    "       atlantis_runtime --gate [--scene <name>] [--variant <v>] [--resolution <W>x<H>] [--runs <n>]\n"
    "                        [--baselines <dir>] [--profile <id>|auto] [--policy <file>] [--json]\n"
    "                        [--output <path>] [--idle-wait on|off] [--preheat-seconds <s>] [--pin-process on|off]\n"
    "                        [--require-mains on|off]\n"
    "       atlantis_runtime --gate --record --record-to <dir> --reason-category <1-4> --reason <text>\n"
    "                        [--sessions <n>] [--session-gap-minutes <m>] [the --gate options above]\n"
    "       atlantis_runtime --gate --applies [--applicability <file>]   (changed paths on stdin)\n"
    "       atlantis_runtime --canary [--output <path>] [--json] [--pin-process on|off]\n"
    "       atlantis_runtime --vfx-preview <avfx-path> [--vfx-capture-dir <dir>] [--vfx-ticks <t0,t1,...>]\n"
    "                        [--vfx-seed <u32>] [--scene <name>] [--render-path forward|deferred]\n"
    "\n"
    "<name> is one of: integrated_showcase_demo, ibl_material_demo, pbr_normal_map_demo, "
    "pbr_materials_showcase\n"
    "<v> is one of: baseline, no-point-lights, no-fog, no-bloom\n";

[[nodiscard]] const SceneWhitelistEntry* findByName(std::span<const SceneWhitelistEntry> whitelist,
                                                      std::string_view name) {
  for (const auto& entry : whitelist) {
    if (entry.name == name) return &entry;
  }
  return nullptr;
}

// Every PrintErrorAndExit path shares one message shape: "atlantis_runtime: <diagnostic>\n\n<usage>".
[[nodiscard]] CommandLineResult makeError(std::string_view diagnostic) {
  CommandLineResult result;
  result.outcome = CommandLineOutcome::PrintErrorAndExit;
  result.message = std::string("atlantis_runtime: ").append(diagnostic).append("\n\n").append(kUsageText);
  return result;
}

// Decimal digits only, in [minimum, maximum].
[[nodiscard]] bool parseUnsigned(std::string_view text, unsigned int minimum, unsigned int maximum,
                                  unsigned int& out) {
  if (text.empty() || text.size() > 9) return false;
  std::uint64_t value = 0;
  for (const char c : text) {
    if (c < '0' || c > '9') return false;
    value = value * 10 + static_cast<std::uint64_t>(c - '0');
  }
  if (value < minimum || value > maximum) return false;
  out = static_cast<unsigned int>(value);
  return true;
}

// A decimal number with an optional fraction ("90", "2.5"), in [minimum, maximum].
[[nodiscard]] bool parseDecimal(std::string_view text, double minimum, double maximum, double& out) {
  if (text.empty() || text.size() > 12) return false;
  std::size_t dots = 0;
  for (const char c : text) {
    if (c == '.') {
      ++dots;
    } else if (c < '0' || c > '9') {
      return false;
    }
  }
  if (dots > 1 || text.front() == '.' || text.back() == '.') return false;
  double value = 0.0;
  const auto result = std::from_chars(text.data(), text.data() + text.size(), value);
  if (result.ec != std::errc() || result.ptr != text.data() + text.size()) return false;
  if (value < minimum || value > maximum) return false;
  out = value;
  return true;
}

[[nodiscard]] std::optional<BenchmarkVariant> parseVariant(std::string_view text) {
  if (text == "baseline") return BenchmarkVariant::Baseline;
  if (text == "no-point-lights") return BenchmarkVariant::NoPointLights;
  if (text == "no-fog") return BenchmarkVariant::NoFog;
  if (text == "no-bloom") return BenchmarkVariant::NoBloom;
  return std::nullopt;
}

}  // namespace

std::string_view toString(BenchmarkVariant variant) noexcept {
  switch (variant) {
    case BenchmarkVariant::Baseline: return "baseline";
    case BenchmarkVariant::NoPointLights: return "no-point-lights";
    case BenchmarkVariant::NoFog: return "no-fog";
    case BenchmarkVariant::NoBloom: return "no-bloom";
  }
  return "baseline";
}

CommandLineResult parseCommandLine(int argc, char** argv, std::span<const SceneWhitelistEntry> whitelist) {
  int sceneCount = 0;
  int helpCount = 0;
  int listScenesCount = 0;
  int execCount = 0;
  int listenCount = 0;
  int sessionFileCount = 0;
  int editorCount = 0;
  int headlessCount = 0;       // Spec 0327 / ADR 0361 D4
  int parentWindowCount = 0;   // Spec 0064 / ADR-0126 D2
  int noPickGeometryCount = 0; // Spec 0064 / ADR-0128 D2
  std::string_view parentWindowText;
  std::string_view requestedSceneName;
  std::string_view execScript;
  std::string_view listenPort;
  std::string_view sessionFile;
  std::optional<std::string> assetBuildProfile;
  std::optional<atlantis::asset_system::AssetGuid> assetGeneration;
  std::optional<std::string> catalogPath;
  std::optional<atlantis::asset_system::AssetGuid> sceneGuid;
  std::optional<std::string> catalogSourcePath;
  std::optional<std::string> assetsRootPath;
  std::optional<std::string> shaderManifestPath;
  std::optional<std::string> defaultEnvironmentPath;
  std::optional<std::string> defaultEnvironmentMetaPath;
  bool allowSceneSaveAs = false;
  bool allowPrefabRegistration = false;
  bool projectAssets = false;
  std::optional<RenderPath> renderPath;
  std::optional<DiffuseGiMode> diffuseGiMode;
  std::optional<SpecularGiMode> specularGiMode;
  std::optional<GiQualityTier> giQualityTier;
  std::optional<GiDebugView> giDebugView;
  // Spec 0059 / ADR-0117 D1: --benchmark and its options.
  int benchmarkCount = 0, warmupCount = 0, framesCount = 0, resolutionCount = 0, variantCount = 0;
  int jsonCount = 0, outputCount = 0, baselineCount = 0, seriesCount = 0, gpuTimingCount = 0;
  std::string_view benchmarkScene, warmupText, framesText, resolutionText, variantText, outputPath, baselinePath;
  std::string_view gpuTimingText;
  // Plan 0060 M3 (ADR-0119 D5): --gate and its options; --warmup-seconds is the benchmark's.
  int gateCount = 0, recordCount = 0, appliesCount = 0, runsCount = 0, baselinesCount = 0, profileCount = 0;
  int policyCount = 0, idleWaitCount = 0, preheatCount = 0, sessionsCount = 0, gapCount = 0, categoryCount = 0;
  int reasonCount = 0, recordToCount = 0, applicabilityCount = 0, warmupSecondsCount = 0, pinCount = 0;
  int requireMainsCount = 0, canaryCount = 0;
  std::string_view pinText, requireMainsText;
  std::string_view runsText, baselinesDir, profileId, policyPath, idleWaitText, preheatText, sessionsText, gapText;
  std::string_view categoryText, reasonText, recordTo, applicabilityPath, warmupSecondsText;
  // Spec 0289 R4 / ADR 0326 D3: executable-private --vfx-preview mode.
  int vfxPreviewCount = 0, vfxCaptureDirCount = 0, vfxTicksCount = 0, vfxSeedCount = 0;
  std::string_view vfxPreviewPath, vfxCaptureDir, vfxTicksText, vfxSeedText;

  for (int i = 1; i < argc; ++i) {
    const std::string_view arg = argv[i];
    if (arg == "--scene") {
      if (++sceneCount > 1) return makeError("--scene supplied more than once");
      if (i + 1 >= argc) return makeError("--scene requires a value");
      requestedSceneName = argv[++i];
    } else if (arg == "--project-assets") {
      if (projectAssets) return makeError("--project-assets supplied more than once");
      projectAssets = true;
    } else if (arg == "--allow-prefab-registration") {
      if (allowPrefabRegistration) return makeError("--allow-prefab-registration supplied more than once");
      allowPrefabRegistration = true;
    } else if (arg == "--allow-scene-save-as") {
      if (allowSceneSaveAs) return makeError("--allow-scene-save-as supplied more than once");
      allowSceneSaveAs = true;
    } else if (arg == "--asset-build-profile") {
      if (assetBuildProfile || i + 1 >= argc || std::string_view(argv[i + 1]).starts_with("--"))
        return makeError("--asset-build-profile requires one file");
      assetBuildProfile = argv[++i];
    } else if (arg == "--asset-generation") {
      if (assetGeneration || i + 1 >= argc) return makeError("--asset-generation requires one GUID");
      const auto parsed = atlantis::asset_system::parseAssetGuid(argv[++i]);
      if (parsed.isErr()) return makeError("--asset-generation requires a non-nil canonical GUID");
      assetGeneration = parsed.value();
    } else if (arg == "--catalog") {
      if (catalogPath) return makeError("--catalog supplied more than once");
      if (i + 1 >= argc || std::string_view(argv[i + 1]).empty() || std::string_view(argv[i + 1]).starts_with("--"))
        return makeError("--catalog requires a path");
      catalogPath = argv[++i];
    } else if (arg == "--scene-guid") {
      if (sceneGuid) return makeError("--scene-guid supplied more than once");
      if (i + 1 >= argc) return makeError("--scene-guid requires a non-nil canonical GUID");
      const auto parsed = atlantis::asset_system::parseAssetGuid(argv[++i]);
      if (parsed.isErr()) return makeError("--scene-guid requires a non-nil canonical GUID");
      sceneGuid = parsed.value();
    } else if (arg == "--catalog-source") {
      if (catalogSourcePath) return makeError("--catalog-source supplied more than once");
      if (i + 1 >= argc || std::string_view(argv[i + 1]).empty() || std::string_view(argv[i + 1]).starts_with("--"))
        return makeError("--catalog-source requires a path");
      catalogSourcePath = argv[++i];
    } else if (arg == "--assets-root") {
      if (assetsRootPath) return makeError("--assets-root supplied more than once");
      if (i + 1 >= argc || std::string_view(argv[i + 1]).empty() || std::string_view(argv[i + 1]).starts_with("--"))
        return makeError("--assets-root requires a directory path");
      assetsRootPath = argv[++i];
    } else if (arg == "--shader-manifest") {
      if (shaderManifestPath) return makeError("--shader-manifest supplied more than once");
      if (i + 1 >= argc || std::string_view(argv[i + 1]).empty() || std::string_view(argv[i + 1]).starts_with("--"))
        return makeError("--shader-manifest requires a path");
      shaderManifestPath = argv[++i];
    } else if (arg == "--default-environment") {
      if (defaultEnvironmentPath) return makeError("--default-environment supplied more than once");
      if (i + 1 >= argc || std::string_view(argv[i + 1]).empty() || std::string_view(argv[i + 1]).starts_with("--"))
        return makeError("--default-environment requires a path");
      defaultEnvironmentPath = argv[++i];
    } else if (arg == "--default-environment-meta") {
      if (defaultEnvironmentMetaPath) return makeError("--default-environment-meta supplied more than once");
      if (i + 1 >= argc || std::string_view(argv[i + 1]).empty() || std::string_view(argv[i + 1]).starts_with("--"))
        return makeError("--default-environment-meta requires a path");
      defaultEnvironmentMetaPath = argv[++i];
    } else if (arg == "--exec") {
      if (++execCount > 1) return makeError("--exec supplied more than once");
      if (i + 1 >= argc) return makeError("--exec requires a value");
      execScript = argv[++i];
    } else if (arg == "--listen") {
      if (++listenCount > 1) return makeError("--listen supplied more than once");
      if (i + 1 >= argc) return makeError("--listen requires a value");
      listenPort = argv[++i];
    } else if (arg == "--session-file") {
      if (++sessionFileCount > 1) return makeError("--session-file supplied more than once");
      if (i + 1 >= argc) return makeError("--session-file requires a value");
      sessionFile = argv[++i];
    } else if (arg == "--editor") {
      if (++editorCount > 1) return makeError("--editor supplied more than once");
    } else if (arg == "--headless") {
      if (++headlessCount > 1) return makeError("--headless supplied more than once");
    } else if (arg == "--parent-window") {
      if (++parentWindowCount > 1) return makeError("--parent-window supplied more than once");
      if (i + 1 >= argc) return makeError("--parent-window requires a value");
      parentWindowText = argv[++i];
    } else if (arg == "--no-pick-geometry") {
      if (++noPickGeometryCount > 1) return makeError("--no-pick-geometry supplied more than once");
    } else if (arg == "--render-path") {
      if (renderPath) return makeError("--render-path supplied more than once");
      if (i + 1 >= argc) return makeError("--render-path requires forward or deferred");
      const std::string_view path = argv[++i];
      if (path == "forward") renderPath = RenderPath::Forward;
      else if (path == "deferred") renderPath = RenderPath::Deferred;
      else return makeError(std::string("unrecognized --render-path value: ").append(path));
    } else if (arg == "--diffuse-gi") {
      if (diffuseGiMode) return makeError("--diffuse-gi supplied more than once");
      if (i + 1 >= argc) return makeError("--diffuse-gi requires legacy, probe-world, probe-hybrid, or probe-surfel");
      const std::string_view mode = argv[++i];
      if (mode == "legacy") diffuseGiMode = DiffuseGiMode::Legacy;
      else if (mode == "probe-world") diffuseGiMode = DiffuseGiMode::ProbeWorld;
      else if (mode == "probe-hybrid") diffuseGiMode = DiffuseGiMode::ProbeHybrid;
      else if (mode == "probe-surfel") diffuseGiMode = DiffuseGiMode::ProbeSurfel;
      else return makeError(std::string("unrecognized --diffuse-gi value: ").append(mode));
    } else if (arg == "--specular-gi") {
      if (specularGiMode) return makeError("--specular-gi supplied more than once");
      if (i + 1 >= argc) return makeError("--specular-gi requires off or hybrid");
      const std::string_view mode = argv[++i];
      if (mode == "off") specularGiMode = SpecularGiMode::Off;
      else if (mode == "hybrid") specularGiMode = SpecularGiMode::Hybrid;
      else return makeError(std::string("unrecognized --specular-gi value: ").append(mode));
    } else if (arg == "--gi-quality") {
      if (giQualityTier) return makeError("--gi-quality supplied more than once");
      if (i + 1 >= argc) return makeError("--gi-quality requires off, low, medium, or high");
      const std::string_view tier = argv[++i];
      if (tier == "off") giQualityTier = GiQualityTier::Off;
      else if (tier == "low") giQualityTier = GiQualityTier::Low;
      else if (tier == "medium") giQualityTier = GiQualityTier::Medium;
      else if (tier == "high") giQualityTier = GiQualityTier::High;
      else return makeError(std::string("unrecognized --gi-quality value: ").append(tier));
    } else if (arg == "--gi-debug-view") {
      if (giDebugView) return makeError("--gi-debug-view supplied more than once");
      if (i + 1 >= argc) return makeError("--gi-debug-view requires a view name");
      const std::string_view v = argv[++i];
      if (v == "off") giDebugView = GiDebugView::Off;
      else if (v == "diffuse-gi") giDebugView = GiDebugView::DiffuseGiOnly;
      else if (v == "world-weight") giDebugView = GiDebugView::WorldWeight;
      else if (v == "surfel-weight") giDebugView = GiDebugView::SurfelWeight;
      else if (v == "surfel-gi") giDebugView = GiDebugView::SurfelGiOnly;
      else if (v == "cascade") giDebugView = GiDebugView::CascadeCoverage;
      else if (v == "far-field") giDebugView = GiDebugView::FarFieldSkyVis;
      else if (v == "surfel-ao") giDebugView = GiDebugView::SurfelBentAo;
      else if (v == "specular-gi") giDebugView = GiDebugView::SpecularGiOnly;
      else if (v == "specular-weight") giDebugView = GiDebugView::SpecularWeight;
      else if (v == "specular-hit") giDebugView = GiDebugView::SpecularHitSource;
      else return makeError(std::string("unrecognized --gi-debug-view value: ").append(v));
    } else if (arg == "--benchmark") {
      if (++benchmarkCount > 1) return makeError("--benchmark supplied more than once");
      if (i + 1 >= argc) return makeError("--benchmark requires a scene name");
      benchmarkScene = argv[++i];
    } else if (arg == "--warmup") {
      if (++warmupCount > 1) return makeError("--warmup supplied more than once");
      if (i + 1 >= argc) return makeError("--warmup requires a value");
      warmupText = argv[++i];
    } else if (arg == "--frames") {
      if (++framesCount > 1) return makeError("--frames supplied more than once");
      if (i + 1 >= argc) return makeError("--frames requires a value");
      framesText = argv[++i];
    } else if (arg == "--resolution") {
      if (++resolutionCount > 1) return makeError("--resolution supplied more than once");
      if (i + 1 >= argc) return makeError("--resolution requires a value");
      resolutionText = argv[++i];
    } else if (arg == "--variant") {
      if (++variantCount > 1) return makeError("--variant supplied more than once");
      if (i + 1 >= argc) return makeError("--variant requires a value");
      variantText = argv[++i];
    } else if (arg == "--json") {
      if (++jsonCount > 1) return makeError("--json supplied more than once");
    } else if (arg == "--output") {
      if (++outputCount > 1) return makeError("--output supplied more than once");
      if (i + 1 >= argc) return makeError("--output requires a value");
      outputPath = argv[++i];
    } else if (arg == "--baseline") {
      if (++baselineCount > 1) return makeError("--baseline supplied more than once");
      if (i + 1 >= argc) return makeError("--baseline requires a value");
      baselinePath = argv[++i];
    } else if (arg == "--series") {
      if (++seriesCount > 1) return makeError("--series supplied more than once");
    } else if (arg.rfind("--gpu-timing=", 0) == 0) {
      if (++gpuTimingCount > 1) return makeError("--gpu-timing supplied more than once");
      gpuTimingText = arg.substr(std::string_view("--gpu-timing=").size());
    } else if (arg == "--warmup-seconds") {
      if (++warmupSecondsCount > 1) return makeError("--warmup-seconds supplied more than once");
      if (i + 1 >= argc) return makeError("--warmup-seconds requires a value");
      warmupSecondsText = argv[++i];
    } else if (arg == "--pin-process") {
      if (++pinCount > 1) return makeError("--pin-process supplied more than once");
      if (i + 1 >= argc) return makeError("--pin-process requires a value");
      pinText = argv[++i];
    } else if (arg == "--canary") {
      if (++canaryCount > 1) return makeError("--canary supplied more than once");
    } else if (arg == "--require-mains") {
      if (++requireMainsCount > 1) return makeError("--require-mains supplied more than once");
      if (i + 1 >= argc) return makeError("--require-mains requires a value");
      requireMainsText = argv[++i];
    } else if (arg == "--gate") {
      if (++gateCount > 1) return makeError("--gate supplied more than once");
    } else if (arg == "--record") {
      if (++recordCount > 1) return makeError("--record supplied more than once");
    } else if (arg == "--applies") {
      if (++appliesCount > 1) return makeError("--applies supplied more than once");
    } else if (arg == "--runs") {
      if (++runsCount > 1) return makeError("--runs supplied more than once");
      if (i + 1 >= argc) return makeError("--runs requires a value");
      runsText = argv[++i];
    } else if (arg == "--baselines") {
      if (++baselinesCount > 1) return makeError("--baselines supplied more than once");
      if (i + 1 >= argc) return makeError("--baselines requires a value");
      baselinesDir = argv[++i];
    } else if (arg == "--profile") {
      if (++profileCount > 1) return makeError("--profile supplied more than once");
      if (i + 1 >= argc) return makeError("--profile requires a value");
      profileId = argv[++i];
    } else if (arg == "--policy") {
      if (++policyCount > 1) return makeError("--policy supplied more than once");
      if (i + 1 >= argc) return makeError("--policy requires a value");
      policyPath = argv[++i];
    } else if (arg == "--idle-wait") {
      if (++idleWaitCount > 1) return makeError("--idle-wait supplied more than once");
      if (i + 1 >= argc) return makeError("--idle-wait requires a value");
      idleWaitText = argv[++i];
    } else if (arg == "--preheat-seconds") {
      if (++preheatCount > 1) return makeError("--preheat-seconds supplied more than once");
      if (i + 1 >= argc) return makeError("--preheat-seconds requires a value");
      preheatText = argv[++i];
    } else if (arg == "--sessions") {
      if (++sessionsCount > 1) return makeError("--sessions supplied more than once");
      if (i + 1 >= argc) return makeError("--sessions requires a value");
      sessionsText = argv[++i];
    } else if (arg == "--session-gap-minutes") {
      if (++gapCount > 1) return makeError("--session-gap-minutes supplied more than once");
      if (i + 1 >= argc) return makeError("--session-gap-minutes requires a value");
      gapText = argv[++i];
    } else if (arg == "--reason-category") {
      if (++categoryCount > 1) return makeError("--reason-category supplied more than once");
      if (i + 1 >= argc) return makeError("--reason-category requires a value");
      categoryText = argv[++i];
    } else if (arg == "--reason") {
      if (++reasonCount > 1) return makeError("--reason supplied more than once");
      if (i + 1 >= argc) return makeError("--reason requires a value");
      reasonText = argv[++i];
    } else if (arg == "--record-to") {
      if (++recordToCount > 1) return makeError("--record-to supplied more than once");
      if (i + 1 >= argc) return makeError("--record-to requires a value");
      recordTo = argv[++i];
    } else if (arg == "--applicability") {
      if (++applicabilityCount > 1) return makeError("--applicability supplied more than once");
      if (i + 1 >= argc) return makeError("--applicability requires a value");
      applicabilityPath = argv[++i];
    } else if (arg == "--vfx-preview") {
      if (++vfxPreviewCount > 1) return makeError("--vfx-preview supplied more than once");
      if (i + 1 >= argc || std::string_view(argv[i + 1]).empty() || std::string_view(argv[i + 1]).starts_with("--"))
        return makeError("--vfx-preview requires an .avfx file path");
      vfxPreviewPath = argv[++i];
    } else if (arg == "--vfx-capture-dir") {
      if (++vfxCaptureDirCount > 1) return makeError("--vfx-capture-dir supplied more than once");
      if (i + 1 >= argc || std::string_view(argv[i + 1]).empty() || std::string_view(argv[i + 1]).starts_with("--"))
        return makeError("--vfx-capture-dir requires a directory path");
      vfxCaptureDir = argv[++i];
    } else if (arg == "--vfx-ticks") {
      if (++vfxTicksCount > 1) return makeError("--vfx-ticks supplied more than once");
      if (i + 1 >= argc || std::string_view(argv[i + 1]).empty() || std::string_view(argv[i + 1]).starts_with("--"))
        return makeError("--vfx-ticks requires a comma-separated list of tick indices");
      vfxTicksText = argv[++i];
    } else if (arg == "--vfx-seed") {
      if (++vfxSeedCount > 1) return makeError("--vfx-seed supplied more than once");
      if (i + 1 >= argc || std::string_view(argv[i + 1]).empty())
        return makeError("--vfx-seed requires an unsigned 32-bit integer");
      vfxSeedText = argv[++i];
    } else if (arg == "--help") {
      if (++helpCount > 1) return makeError("--help supplied more than once");
    } else if (arg == "--list-scenes") {
      if (++listScenesCount > 1) return makeError("--list-scenes supplied more than once");
    } else {
      // Covers an unknown flag, a bare positional argument, and the
      // explicitly-unsupported single-token "--scene=<name>" form
      // (Spec 0032 Non-Goals / Alternatives Considered) -- none of
      // these ever literally equal "--scene"/"--help"/"--list-scenes",
      // so all three fall into this one bucket by construction, with
      // no special-cased message.
      return makeError(std::string("unrecognized argument: ").append(arg));
    }
  }

  const bool hasDynamicFlags =
      catalogPath.has_value() || sceneGuid.has_value() || catalogSourcePath.has_value() || assetsRootPath.has_value();
  if (hasDynamicFlags && (helpCount > 0 || listScenesCount > 0)) {
    return makeError("--catalog, --scene-guid, --catalog-source and --assets-root may not be combined with --help "
                     "or --list-scenes");
  }
  if (hasDynamicFlags && (benchmarkCount > 0 || gateCount > 0 || canaryCount > 0)) {
    return makeError("--catalog, --scene-guid, --catalog-source and --assets-root may not be combined with "
                     "--benchmark, --gate or --canary");
  }
  if (sceneCount > 0 && (sceneGuid.has_value() || catalogPath.has_value())) {
    return makeError("--scene may not be combined with --scene-guid or --catalog");
  }
  if (catalogPath.has_value() && !sceneGuid.has_value()) {
    return makeError("--catalog requires --scene-guid");
  }
  if (catalogPath.has_value() && (assetBuildProfile.has_value() || assetGeneration.has_value())) {
    return makeError("--catalog may not be combined with --asset-build-profile or --asset-generation");
  }
  if (catalogSourcePath.has_value() != assetsRootPath.has_value()) {
    return makeError("--catalog-source and --assets-root must be supplied together");
  }
  if ((catalogSourcePath.has_value() || assetsRootPath.has_value()) && !catalogPath.has_value()) {
    return makeError("--catalog-source and --assets-root require --catalog");
  }
  if (catalogPath.has_value() && !catalogSourcePath.has_value() &&
      (allowSceneSaveAs || allowPrefabRegistration || projectAssets)) {
    return makeError("--allow-scene-save-as, --allow-prefab-registration and --project-assets with --catalog "
                     "require both --catalog-source and --assets-root");
  }

  if (defaultEnvironmentPath.has_value() != defaultEnvironmentMetaPath.has_value()) {
    return makeError("--default-environment and --default-environment-meta must be supplied together");
  }
  const bool hasRelocatableFlags = shaderManifestPath.has_value() || defaultEnvironmentPath.has_value();
  if (hasRelocatableFlags && (helpCount > 0 || listScenesCount > 0 || gateCount > 0 || canaryCount > 0)) {
    return makeError("--shader-manifest and --default-environment require scene or benchmark mode");
  }

  const int modesRequested = (sceneCount > 0 ? 1 : 0) + (helpCount > 0 ? 1 : 0) + (listScenesCount > 0 ? 1 : 0);
  if (modesRequested > 1) {
    return makeError("--help, --list-scenes, and --scene may not be combined");
  }

  if (execCount > 0 && (helpCount > 0 || listScenesCount > 0)) {
    return makeError("--exec runs a scene; it may not be combined with --help or --list-scenes");
  }

  if ((listenCount > 0 || sessionFileCount > 0) && (helpCount > 0 || listScenesCount > 0)) {
    return makeError("--listen runs a scene; it may not be combined with --help or --list-scenes");
  }
  if (sessionFileCount > 0 && listenCount == 0) return makeError("--session-file requires --listen");
  // Plan 0056 P10 (J9): the editor and an --exec script would both drive the
  // frame.
  if (editorCount > 0 && (helpCount > 0 || listScenesCount > 0)) {
    return makeError("--editor runs a scene; it may not be combined with --help or --list-scenes");
  }
  if (editorCount > 0 && execCount > 0) return makeError("--editor and --exec may not be combined");
  // Spec 0064 / ADR-0126 D2: the child window is a host's Viewport; the
  // in-process editor has its own window and layout.
  if (assetGeneration && !assetBuildProfile) return makeError("--asset-generation requires --asset-build-profile");
  if (renderPath && (gateCount || canaryCount || helpCount || listScenesCount))
    return makeError("--render-path requires scene or benchmark mode");
  if (diffuseGiMode && (gateCount || canaryCount || helpCount || listScenesCount))
    return makeError("--diffuse-gi requires scene or benchmark mode");
  if (specularGiMode && (gateCount || canaryCount || helpCount || listScenesCount))
    return makeError("--specular-gi requires scene or benchmark mode");
  if (specularGiMode && *specularGiMode != SpecularGiMode::Off && renderPath != RenderPath::Deferred)
    return makeError("--specular-gi hybrid requires --render-path deferred");
  if (giQualityTier && (gateCount || canaryCount || helpCount || listScenesCount))
    return makeError("--gi-quality requires scene or benchmark mode");
  if (giQualityTier && (diffuseGiMode || specularGiMode))
    return makeError("--gi-quality may not be combined with --diffuse-gi or --specular-gi");
  if (giQualityTier && (*giQualityTier == GiQualityTier::Medium || *giQualityTier == GiQualityTier::High) &&
      renderPath != RenderPath::Deferred)
    return makeError("--gi-quality medium|high requires --render-path deferred");
  if (giDebugView && (gateCount || canaryCount || helpCount || listScenesCount))
    return makeError("--gi-debug-view requires scene or benchmark mode");
  if (assetBuildProfile && (benchmarkCount || gateCount || canaryCount || helpCount || listScenesCount))
    return makeError("--asset-build-profile is only available when running a scene");
  if (allowSceneSaveAs && (benchmarkCount || gateCount || canaryCount || helpCount || listScenesCount))
    return makeError("--allow-scene-save-as is only available when running a scene");
  if (projectAssets && (benchmarkCount || gateCount || canaryCount || helpCount || listScenesCount))
    return makeError("--project-assets is only available when running a scene");
  if (allowPrefabRegistration && (benchmarkCount || gateCount || canaryCount || helpCount || listScenesCount))
    return makeError("--allow-prefab-registration is only available when running a scene");
  if (parentWindowCount > 0 && editorCount > 0) return makeError("--parent-window and --editor may not be combined");
  if (headlessCount > 0 && (editorCount > 0 || parentWindowCount > 0)) {
    return makeError("--headless may not be combined with --editor or --parent-window");
  }
  if (headlessCount > 0 && (benchmarkCount > 0 || gateCount > 0 || canaryCount > 0 || helpCount > 0 || listScenesCount > 0)) {
    return makeError("--headless runs a scene; it may not be combined with --benchmark, --gate, --canary, --help or --list-scenes");
  }
  if ((parentWindowCount > 0 || noPickGeometryCount > 0) &&
      (benchmarkCount > 0 || gateCount > 0 || canaryCount > 0 || helpCount > 0 || listScenesCount > 0)) {
    return makeError("--parent-window and --no-pick-geometry run a scene; they may not be combined with --benchmark, "
                     "--gate, --canary, --help or --list-scenes");
  }
  // Spec 0059 / ADR-0117 D1: the benchmark measures a scene; nothing else may drive it.
  const int benchmarkOptions = warmupCount + framesCount + resolutionCount + variantCount + jsonCount + outputCount +
                               baselineCount + seriesCount + gpuTimingCount + warmupSecondsCount + pinCount;
  // Plan 0060 M3: --variant, --resolution, --json and --output are shared with --gate; the rest are the
  // benchmark's alone.
  const int benchmarkOnlyOptions = warmupCount + framesCount + baselineCount + seriesCount + gpuTimingCount +
                                   warmupSecondsCount;
  const int gateOnlyOptions = runsCount + baselinesCount + profileCount + policyCount + idleWaitCount + preheatCount +
                              recordCount + appliesCount + sessionsCount + gapCount + categoryCount + reasonCount +
                              recordToCount + applicabilityCount + requireMainsCount;
  if (canaryCount > 0) {
    if (benchmarkCount > 0 || gateCount > 0 || execCount > 0 || listenCount > 0 || sessionFileCount > 0 ||
        editorCount > 0 || helpCount > 0 || listScenesCount > 0 || sceneCount > 0) {
      return makeError("--canary may not be combined with --benchmark, --gate, --scene, --exec, --listen, "
                       "--session-file, --editor, --help or --list-scenes");
    }
    if (warmupCount + framesCount + resolutionCount + variantCount + baselineCount + seriesCount + gpuTimingCount +
            warmupSecondsCount + gateOnlyOptions >
        0) {
      return makeError("--canary takes only --output, --json and --pin-process");
    }
    CanaryRequest request;
    request.json = jsonCount > 0;
    if (outputCount > 0) request.outputPath = std::string(outputPath);
    if (pinCount > 0) {
      if (pinText == "on") {
        request.pinProcess = true;
      } else if (pinText == "off") {
        request.pinProcess = false;
      } else {
        return makeError(std::string("invalid --pin-process value (on or off): ").append(pinText));
      }
    }
    CommandLineResult result;
    result.outcome = CommandLineOutcome::RunScene;
    result.canary = std::move(request);
    return result;
  }
  if (benchmarkCount == 0 && gateCount == 0 && benchmarkOptions > 0) {
    return makeError("--warmup, --frames, --resolution, --variant, --json, --output, --baseline, --series and "
                     "--gpu-timing require --benchmark");
  }
  if (gateCount == 0 && gateOnlyOptions > 0) {
    return makeError("--runs, --baselines, --profile, --policy, --idle-wait, --preheat-seconds, --record, --applies, "
                     "--sessions, --session-gap-minutes, --reason-category, --reason, --record-to, --applicability and "
                     "--require-mains require --gate");
  }
  const int vfxSubOptions = vfxCaptureDirCount + vfxTicksCount + vfxSeedCount;
  if (vfxPreviewCount == 0 && vfxSubOptions > 0) {
    return makeError("--vfx-capture-dir, --vfx-ticks and --vfx-seed require --vfx-preview");
  }
  std::optional<VfxPreviewRequest> vfxPreviewReq;
  if (vfxPreviewCount > 0) {
    if (benchmarkCount > 0 || gateCount > 0 || canaryCount > 0 || execCount > 0 || listenCount > 0 ||
        sessionFileCount > 0 || editorCount > 0 || helpCount > 0 || listScenesCount > 0) {
      return makeError("--vfx-preview may not be combined with --benchmark, --gate, --canary, --exec, --listen, "
                       "--session-file, --editor, --help or --list-scenes");
    }
    VfxPreviewRequest req;
    req.avfxPath = std::string(vfxPreviewPath);
    if (vfxCaptureDirCount > 0) {
      req.captureDir = std::string(vfxCaptureDir);
    }
    if (vfxTicksCount > 0) {
      std::size_t pos = 0;
      while (pos <= vfxTicksText.size()) {
        const std::size_t comma = vfxTicksText.find(',', pos);
        const std::string_view tok =
            comma == std::string_view::npos ? vfxTicksText.substr(pos) : vfxTicksText.substr(pos, comma - pos);
        unsigned int tickVal = 0;
        if (!parseUnsigned(tok, 0, 100000, tickVal)) {
          return makeError(std::string("invalid --vfx-ticks value: ").append(vfxTicksText));
        }
        req.captureTicks.push_back(static_cast<std::uint32_t>(tickVal));
        if (req.captureTicks.size() > 32U) {
          return makeError("--vfx-ticks accepts at most 32 tick indices");
        }
        if (comma == std::string_view::npos) break;
        pos = comma + 1;
      }
      std::sort(req.captureTicks.begin(), req.captureTicks.end());
      req.captureTicks.erase(std::unique(req.captureTicks.begin(), req.captureTicks.end()), req.captureTicks.end());
    } else if (req.captureDir.has_value()) {
      req.captureTicks = {0U, 18U, 26U, 44U};
    }
    if (vfxSeedCount > 0) {
      std::uint32_t seedVal = 0;
      const auto res = std::from_chars(vfxSeedText.data(), vfxSeedText.data() + vfxSeedText.size(), seedVal);
      if (res.ec != std::errc() || res.ptr != vfxSeedText.data() + vfxSeedText.size()) {
        return makeError(std::string("invalid --vfx-seed value: ").append(vfxSeedText));
      }
      req.seed = seedVal;
    }
    vfxPreviewReq = std::move(req);
  }
  if (gateCount > 0) {
    if (benchmarkCount > 0 || execCount > 0 || listenCount > 0 || sessionFileCount > 0 || editorCount > 0 ||
        helpCount > 0 || listScenesCount > 0) {
      return makeError("--gate may not be combined with --benchmark, --exec, --listen, --session-file, --editor, "
                       "--help or --list-scenes");
    }
    if (benchmarkOnlyOptions > 0) {
      return makeError("--warmup, --frames, --baseline, --series, --gpu-timing and --warmup-seconds require "
                       "--benchmark");
    }
    GateRequest request;
    if (sceneCount > 0) request.sceneName = std::string(requestedSceneName);
    if (const SceneWhitelistEntry* entry = findByName(whitelist, request.sceneName)) request.scene = entry->selection;
    if (recordCount > 0 && appliesCount > 0) return makeError("--record and --applies may not be combined");
    request.mode = recordCount > 0 ? GateRequest::Mode::Record
                                   : (appliesCount > 0 ? GateRequest::Mode::Applies : GateRequest::Mode::Gate);
    if (request.mode == GateRequest::Mode::Applies) {
      if (sceneCount + variantCount + resolutionCount + runsCount + baselinesCount + profileCount + policyCount +
              idleWaitCount + preheatCount + pinCount + requireMainsCount + jsonCount + outputCount + sessionsCount +
              gapCount + categoryCount + reasonCount + recordToCount >
          0) {
        return makeError("--applies takes only --applicability");
      }
    } else if (applicabilityCount > 0) {
      return makeError("--applicability requires --applies");
    }
    if (request.mode != GateRequest::Mode::Record &&
        sessionsCount + gapCount + categoryCount + reasonCount + recordToCount > 0) {
      return makeError("--sessions, --session-gap-minutes, --reason-category, --reason and --record-to require "
                       "--record");
    }
    if (variantCount > 0) {
      const auto variant = parseVariant(variantText);
      if (!variant.has_value()) return makeError(std::string("unrecognized --variant value: ").append(variantText));
      request.variant = *variant;
    }
    if (resolutionCount > 0) {
      const auto x = resolutionText.find('x');
      if (x == std::string_view::npos || !parseUnsigned(resolutionText.substr(0, x), 1, 16384, request.width) ||
          !parseUnsigned(resolutionText.substr(x + 1), 1, 16384, request.height)) {
        return makeError(std::string("invalid --resolution (expected <W>x<H>): ").append(resolutionText));
      }
    }
    if (runsCount > 0) {
      unsigned int runs = 0;
      if (!parseUnsigned(runsText, 1, 100, runs)) return makeError(std::string("invalid --runs: ").append(runsText));
      request.runs = runs;
    }
    if (preheatCount > 0) {
      double seconds = 0.0;
      if (!parseDecimal(preheatText, 0.0, 3600.0, seconds)) {
        return makeError(std::string("invalid --preheat-seconds: ").append(preheatText));
      }
      request.preheatSeconds = seconds;
    }
    if (idleWaitCount > 0) {
      if (idleWaitText == "on") {
        request.idleWait = true;
      } else if (idleWaitText == "off") {
        request.idleWait = false;
      } else {
        return makeError(std::string("invalid --idle-wait value (on or off): ").append(idleWaitText));
      }
    }
    if (pinCount > 0) {
      if (pinText == "on") {
        request.pinProcess = true;
      } else if (pinText == "off") {
        request.pinProcess = false;
      } else {
        return makeError(std::string("invalid --pin-process value (on or off): ").append(pinText));
      }
    }
    if (requireMainsCount > 0) {
      if (requireMainsText == "on") {
        request.requireMains = true;
      } else if (requireMainsText == "off") {
        request.requireMains = false;
      } else {
        return makeError(std::string("invalid --require-mains value (on or off): ").append(requireMainsText));
      }
    }
    if (baselinesCount > 0) request.baselinesDir = std::string(baselinesDir);
    if (profileCount > 0) request.profileId = std::string(profileId);
    if (policyCount > 0) request.policyPath = std::string(policyPath);
    request.json = jsonCount > 0;
    if (outputCount > 0) request.outputPath = std::string(outputPath);
    if (applicabilityCount > 0) request.applicabilityPath = std::string(applicabilityPath);
    if (request.mode == GateRequest::Mode::Record) {
      if (recordToCount == 0 || categoryCount == 0 || reasonCount == 0) {
        return makeError("--record requires --record-to, --reason-category and --reason (a baseline is only ever "
                         "recorded with a stated reason)");
      }
      if (!parseUnsigned(categoryText, 1, 4, request.reasonCategory)) {
        return makeError(std::string("invalid --reason-category (1 to 4): ").append(categoryText));
      }
      if (reasonText.empty() || reasonText.size() > 2000) return makeError("--reason must be 1 to 2000 characters");
      request.reasonText = std::string(reasonText);
      request.recordTo = std::string(recordTo);
      if (sessionsCount > 0 && !parseUnsigned(sessionsText, 1, 20, request.sessions)) {
        return makeError(std::string("invalid --sessions: ").append(sessionsText));
      }
      if (gapCount > 0 && !parseDecimal(gapText, 0.0, 1440.0, request.sessionGapMinutes)) {
        return makeError(std::string("invalid --session-gap-minutes: ").append(gapText));
      }
    }
    CommandLineResult result;
    result.outcome = CommandLineOutcome::RunScene;
    result.gate = std::move(request);
    return result;
  }
  if (benchmarkCount > 0) {
    if (sceneCount > 0 || execCount > 0 || listenCount > 0 || sessionFileCount > 0 || editorCount > 0 ||
        helpCount > 0 || listScenesCount > 0) {
      return makeError("--benchmark may not be combined with --scene, --exec, --listen, --session-file, --editor, "
                       "--help or --list-scenes");
    }
    BenchmarkRequest request;
    request.sceneName = std::string(benchmarkScene);
    if (const SceneWhitelistEntry* entry = findByName(whitelist, benchmarkScene)) request.scene = entry->selection;
    if (warmupCount > 0 && !parseUnsigned(warmupText, 0, 1000000, request.warmup)) {
      return makeError(std::string("invalid --warmup: ").append(warmupText));
    }
    if (framesCount > 0 && !parseUnsigned(framesText, 1, 1000000, request.frames)) {
      return makeError(std::string("invalid --frames: ").append(framesText));
    }
    if (resolutionCount > 0) {
      const auto x = resolutionText.find('x');
      if (x == std::string_view::npos || !parseUnsigned(resolutionText.substr(0, x), 1, 16384, request.width) ||
          !parseUnsigned(resolutionText.substr(x + 1), 1, 16384, request.height)) {
        return makeError(std::string("invalid --resolution (expected <W>x<H>): ").append(resolutionText));
      }
    }
    if (variantCount > 0) {
      const auto variant = parseVariant(variantText);
      if (!variant.has_value()) return makeError(std::string("unrecognized --variant value: ").append(variantText));
      request.variant = *variant;
    }
    if (pinCount > 0) {
      if (pinText == "on") {
        request.pinProcess = true;
      } else if (pinText == "off") {
        request.pinProcess = false;
      } else {
        return makeError(std::string("invalid --pin-process value (on or off): ").append(pinText));
      }
    }
    if (warmupSecondsCount > 0 && !parseDecimal(warmupSecondsText, 0.0, 3600.0, request.warmupSeconds)) {
      return makeError(std::string("invalid --warmup-seconds: ").append(warmupSecondsText));
    }
    request.json = jsonCount > 0;
    if (outputCount > 0) request.outputPath = std::string(outputPath);
    if (baselineCount > 0) request.baselinePath = std::string(baselinePath);
    request.series = seriesCount > 0;
    if (gpuTimingCount > 0) {
      if (gpuTimingText == "on") {
        request.gpuTiming = true;
      } else if (gpuTimingText == "off") {
        request.gpuTiming = false;
      } else {
        return makeError(std::string("invalid --gpu-timing value (on or off): ").append(gpuTimingText));
      }
    }
    CommandLineResult result;
    result.outcome = CommandLineOutcome::RunScene;
    result.renderPath = renderPath;
    result.diffuseGiMode = diffuseGiMode;
    result.specularGiMode = specularGiMode;
    result.giQualityTier = giQualityTier;
    result.giDebugView = giDebugView;
    result.shaderManifestPath = std::move(shaderManifestPath);
    result.defaultEnvironmentPath = std::move(defaultEnvironmentPath);
    result.defaultEnvironmentMetaPath = std::move(defaultEnvironmentMetaPath);
    result.benchmark = std::move(request);
    return result;
  }

  std::optional<std::uint16_t> port;
  if (listenCount > 0) {
    // Decimal digits only, 0-65535 (0: an ephemeral port).
    std::uint32_t value = 0;
    bool valid = !listenPort.empty() && listenPort.size() <= 5;
    for (const char c : listenPort) {
      if (c < '0' || c > '9') valid = false;
      if (valid) value = value * 10 + static_cast<std::uint32_t>(c - '0');
    }
    if (!valid || value > 65535) return makeError(std::string("invalid --listen port: ").append(listenPort));
    port = static_cast<std::uint16_t>(value);
  }

  if (helpCount > 0) {
    CommandLineResult result;
    result.outcome = CommandLineOutcome::PrintUsageAndExit;
    result.message = std::string(kUsageText);
    return result;
  }

  if (listScenesCount > 0) {
    CommandLineResult result;
    result.outcome = CommandLineOutcome::PrintUsageAndExit;
    std::string names;
    for (const auto& entry : whitelist) {
      names.append(entry.name).append("\n");
    }
    result.message = std::move(names);
    return result;
  }

  SceneSelection selectedScene;
  if (sceneGuid.has_value()) {
    selectedScene = SceneSelection{*sceneGuid, /*disableEnvironmentLight=*/false};
  } else {
    // Rows 16-17 of Plan 0032's own CLI behavior table: "--scene --help"/
    // "--scene --list-scenes" reach here with sceneCount == 1 and
    // requestedSceneName == "--help"/"--list-scenes" -- neither is a
    // whitelist entry name, so findByName() below naturally reports an
    // unrecognized --scene value; no special case needed.
    const std::string_view lookupName = sceneCount > 0 ? requestedSceneName : kDefaultSceneName;
    const SceneWhitelistEntry* matched = findByName(whitelist, lookupName);
    if (matched == nullptr) {
      if (sceneCount > 0) {
        return makeError(std::string("unrecognized --scene value: ").append(requestedSceneName));
      }
      // Caller-precondition violation (see cli.h's own kDefaultSceneName
      // comment): the injected whitelist is missing the default entry --
      // a programmer error, not user input. Matches exit_reason.cpp's
      // own ATLANTIS_CHECK_MSG + defensive-fallback-return pattern (the
      // installed assert handler is not guaranteed to terminate).
      ATLANTIS_CHECK_MSG(false, "parseCommandLine(): whitelist is missing the default scene entry");
      return makeError("internal error: default scene entry not found");
    }
    selectedScene = matched->selection;
  }

  CommandLineResult result;
  result.outcome = CommandLineOutcome::RunScene;
  result.renderPath = renderPath;
  result.diffuseGiMode = diffuseGiMode;
  result.specularGiMode = specularGiMode;
  result.giQualityTier = giQualityTier;
  result.giDebugView = giDebugView;
  result.selectedScene = selectedScene;
  result.catalogPath = std::move(catalogPath);
  result.sceneGuid = sceneGuid;
  result.catalogSourcePath = std::move(catalogSourcePath);
  result.assetsRootPath = std::move(assetsRootPath);
  result.shaderManifestPath = std::move(shaderManifestPath);
  result.defaultEnvironmentPath = std::move(defaultEnvironmentPath);
  result.defaultEnvironmentMetaPath = std::move(defaultEnvironmentMetaPath);
  if (execCount > 0) result.execScript = std::string(execScript);
  result.listenPort = port;
  if (sessionFileCount > 0) result.sessionFile = std::string(sessionFile);
  result.editor = editorCount > 0;
  result.headless = headlessCount > 0;
  if (parentWindowCount > 0) {
    // A decimal handle value, non-zero.
    std::uint64_t value = 0;
    bool valid = !parentWindowText.empty() && parentWindowText.size() <= 20;
    for (const char c : parentWindowText) {
      if (c < '0' || c > '9') valid = false;
      if (valid) value = value * 10 + static_cast<std::uint64_t>(c - '0');
    }
    if (!valid || value == 0) return makeError(std::string("invalid --parent-window handle: ").append(parentWindowText));
    result.parentWindow = value;
  }
  result.noPickGeometry = noPickGeometryCount > 0;
  result.assetBuildProfile = std::move(assetBuildProfile);
  result.assetGeneration = assetGeneration;
  result.allowSceneSaveAs = allowSceneSaveAs;
  result.allowPrefabRegistration = allowPrefabRegistration;
  result.projectAssets = projectAssets;
  result.vfxPreview = std::move(vfxPreviewReq);
  return result;
}

}  // namespace atlantis::runtime::cli

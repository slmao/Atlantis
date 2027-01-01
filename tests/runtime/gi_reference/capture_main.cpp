#include <cmath>
#include <cstdlib>
#include <iostream>
#include <string>
#include <string_view>

#include "capture_scene.h"

namespace {

void printUsage() {
  std::cout
      << "Usage: atlantis_gi_capture [options]\n"
      << "  --scene <cornell|cornell_partition|mesh_room> Built-in scene preset (default: cornell)\n"
      << "  --scene-guid <GUID>                           Cooked catalog scene GUID (mutually exclusive with --scene)\n"
      << "  --catalog <path>                              Cooked asset catalog path (default: build catalog)\n"
      << "  --case <name>                                 Output case directory override (default: scene or guid)\n"
      << "  --camera <front|offscreen_red|active>         Camera preset ('active' for catalog scenes)\n"
      << "  --variant <W-DDA|W-ROMA|S-ROMA|S-ADAPT|S-DDA> GI ablation variant (default: S-ADAPT)\n"
      << "  --width <W>                                   Image width > 0 (default: 80)\n"
      << "  --height <H>                                  Image height > 0 (default: 60)\n"
      << "  --frames <N>                                  Total frames > 0 (default: 32)\n"
      << "  --capture-frames <csv/ranges>                 1-indexed frames to export (e.g. 1,4,8,16,25-32)\n"
      << "  --light-scale <F>                             Light scale >= 0 (default: 1.0)\n"
      << "  --partition-thickness <M>                     Partition thickness in meters\n"
      << "  --diagnostics                                 Replay final captured frame for ws/ww/surfel_gi\n"
      << "  --alignment                                   Also run independent unlit surface-ID alignment pass\n"
      << "  --alignment-only                              Run only the independent surface-ID alignment pass\n"
      << "  --sequence <static|light-step>                Lighting sequence (default: static)\n"
      << "  --constant-field <L0>                         Constant-radiance control override (e.g. 1.75)\n"
      << "  --validation / --no-validation                Enable/disable Vulkan Validation Layers in Release\n"
      << "  --shader-manifest <path>                      Override shader_manifest.json path\n"
      << "  --compute-fixture-dir <path>                  Override hdr_linear_readback.comp.spv directory\n"
      << "  --git-sha <SHA>                               Optional git revision tag for manifest\n"
      << "  --out <dir>                                   Required output root directory\n"
      << "  --help                                        Show this help\n";
}

bool parseInt(const char* text, int& out) {
  try {
    std::size_t idx = 0;
    const std::string s(text);
    const int v = std::stoi(s, &idx);
    if (idx != s.size()) return false;
    out = v;
    return true;
  } catch (...) {
    return false;
  }
}

bool parseDouble(const char* text, double& out) {
  try {
    std::size_t idx = 0;
    const std::string s(text);
    const double v = std::stod(s, &idx);
    if (idx != s.size()) return false;
    out = v;
    return true;
  } catch (...) {
    return false;
  }
}

bool envTruthy(const char* name) {
#if defined(_WIN32)
  char* buf = nullptr;
  std::size_t len = 0;
  if (_dupenv_s(&buf, &len, name) != 0 || buf == nullptr) return false;
  const bool truthy = (buf[0] != '\0' && std::string_view(buf) != "0");
  std::free(buf);
  return truthy;
#else
  const char* v = std::getenv(name);
  return v != nullptr && v[0] != '\0' && std::string_view(v) != "0";
#endif
}

}  // namespace

int main(int argc, char** argv) {
  atlantis::gi_reference::CaptureRunOptions opts{};
#ifdef ATLANTIS_ASSET_CATALOG_PATH
  opts.catalogPath = ATLANTIS_ASSET_CATALOG_PATH;
#endif
#ifdef ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH
  opts.shaderManifestPath = ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH;
#endif
#ifdef ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR
  opts.computeFixtureShaderDir = ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR;
#endif
#ifdef ATLANTIS_GIT_SHA
  opts.gitSha = ATLANTIS_GIT_SHA;
#endif
  opts.enableValidation = envTruthy("ATLANTIS_VVL_FATAL");

  std::string captureFramesSpec;
  for (int i = 1; i < argc; ++i) {
    const std::string_view arg = argv[i];
    if (arg == "--help" || arg == "-h") {
      printUsage();
      return 0;
    }
    auto requireValue = [&](const char*& val) -> bool {
      if (i + 1 >= argc) {
        std::cerr << "Missing value for option: " << arg << "\n";
        return false;
      }
      val = argv[++i];
      return true;
    };
    const char* val = nullptr;
    if (arg == "--scene") {
      if (!requireValue(val)) return 2;
      opts.scene = val;
      opts.sceneExplicit = true;
    } else if (arg == "--scene-guid") {
      if (!requireValue(val)) return 2;
      opts.sceneGuid = val;
    } else if (arg == "--catalog") {
      if (!requireValue(val)) return 2;
      opts.catalogPath = val;
    } else if (arg == "--case") {
      if (!requireValue(val)) return 2;
      opts.caseName = val;
    } else if (arg == "--camera") {
      if (!requireValue(val)) return 2;
      opts.camera = val;
      opts.cameraExplicit = true;
    } else if (arg == "--variant") {
      if (!requireValue(val)) return 2;
      opts.variant = val;
    } else if (arg == "--width") {
      if (!requireValue(val) || !parseInt(val, opts.width)) {
        std::cerr << "Invalid --width\n";
        return 2;
      }
    } else if (arg == "--height") {
      if (!requireValue(val) || !parseInt(val, opts.height)) {
        std::cerr << "Invalid --height\n";
        return 2;
      }
    } else if (arg == "--frames") {
      if (!requireValue(val) || !parseInt(val, opts.frames)) {
        std::cerr << "Invalid --frames\n";
        return 2;
      }
    } else if (arg == "--capture-frames") {
      if (!requireValue(val)) return 2;
      captureFramesSpec = val;
    } else if (arg == "--light-scale") {
      if (!requireValue(val) || !parseDouble(val, opts.lightScale) || !std::isfinite(opts.lightScale) ||
          opts.lightScale < 0.0) {
        std::cerr << "Invalid --light-scale\n";
        return 2;
      }
    } else if (arg == "--partition-thickness") {
      if (!requireValue(val) || !parseDouble(val, opts.partitionThickness) || !std::isfinite(opts.partitionThickness) ||
          opts.partitionThickness < 0.0) {
        std::cerr << "Invalid --partition-thickness\n";
        return 2;
      }
    } else if (arg == "--diagnostics") {
      opts.diagnostics = true;
    } else if (arg == "--alignment") {
      opts.alignment = true;
    } else if (arg == "--alignment-only") {
      opts.alignmentOnly = true;
    } else if (arg == "--sequence") {
      if (!requireValue(val)) return 2;
      opts.sequence = val;
    } else if (arg == "--constant-field") {
      double v = 0.0;
      if (!requireValue(val) || !parseDouble(val, v) || !std::isfinite(v) || v < 0.0) {
        std::cerr << "Invalid --constant-field (must be finite and >= 0)\n";
        return 2;
      }
      opts.constantFieldOverride = static_cast<float>(v);
    } else if (arg == "--validation") {
      opts.enableValidation = true;
    } else if (arg == "--no-validation") {
      opts.enableValidation = false;
    } else if (arg == "--shader-manifest") {
      if (!requireValue(val)) return 2;
      opts.shaderManifestPath = val;
    } else if (arg == "--compute-fixture-dir") {
      if (!requireValue(val)) return 2;
      opts.computeFixtureShaderDir = val;
    } else if (arg == "--git-sha") {
      if (!requireValue(val)) return 2;
      opts.gitSha = val;
    } else if (arg == "--out") {
      if (!requireValue(val)) return 2;
      opts.outRoot = val;
    } else {
      std::cerr << "Unknown option: " << arg << "\n";
      return 2;
    }
  }

  std::string err;
  if (!opts.alignmentOnly && !atlantis::gi_reference::parseCaptureFrameList(captureFramesSpec, opts.frames,
                                                                           opts.captureFrames, err)) {
    std::cerr << "atlantis_gi_capture error: " << err << "\n";
    return 2;
  }

  atlantis::gi_reference::CaptureRunSummary summary{};
  if (!atlantis::gi_reference::runGpuCapture(opts, summary, err)) {
    std::cerr << "atlantis_gi_capture error: " << err << "\n";
    return 1;
  }

  std::cout << "Captured GI GPU output: " << summary.lastOutputDir.string() << " input_id=" << summary.inputId
            << " roma=" << summary.romaResolution << " surface_records=" << summary.surfaceRecordCount
            << " active_surfels=" << summary.activeSurfels << " overflow=" << summary.surfelOverflow
            << " ws_covered_px=" << summary.wsCoveredPixels << " mean_Y=" << summary.lastMeanLuminance;
  if (summary.alignmentReport.has_value()) {
    std::cout << " align_interior_match=" << summary.alignmentReport->interiorMatchRate
              << " align_full_mismatch=" << summary.alignmentReport->fullMismatchCount
              << " align_interior_mismatch=" << summary.alignmentReport->interiorMismatchCount;
  }
  std::cout << "\n";
  return 0;
}

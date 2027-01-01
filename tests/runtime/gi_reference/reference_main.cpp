#include <cmath>
#include <cstdlib>
#include <iostream>
#include <string>
#include <string_view>

#include "reference_scene.h"

namespace {

void printUsage() {
  std::cout
      << "Usage: atlantis_gi_reference [options]\n"
      << "  --scene <cornell|cornell_partition|mesh_room> Built-in scene preset (default: cornell)\n"
      << "  --scene-guid <GUID>                           Cooked catalog scene GUID (mutually exclusive with --scene)\n"
      << "  --catalog <path>                              Cooked asset catalog path (default: build catalog)\n"
      << "  --case <name>                                 Output case directory override (default: scene or guid)\n"
      << "  --camera <front|offscreen_red|active>         Camera preset ('active' for catalog scenes)\n"
      << "  --backend <analytic|bvh>                      Reference backend (default: analytic for cornell, bvh otherwise)\n"
      << "  --direct-mode <area-mc|cornell-grid4>         BVH area-light direct mode (default: area-mc)\n"
      << "  --width <W>                                   Image width > 0 (default: 80)\n"
      << "  --height <H>                                  Image height > 0 (default: 60)\n"
      << "  --spp <N>                                     Samples per pixel > 0 (default: 1024)\n"
      << "  --seed <S>                                    Exact uint32 RNG seed (default: 20261220)\n"
      << "  --light-scale <F>                             Light scale >= 0 (default: 1.0)\n"
      << "  --partition-thickness <M>                     Thin partition thickness in meters\n"
      << "  --threads <N>                                 Worker threads (0 = auto)\n"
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

bool parseUint32(const char* text, std::uint32_t& out) {
  try {
    std::size_t idx = 0;
    const std::string s(text);
    if (!s.empty() && s[0] == '-') return false;
    const unsigned long long v = std::stoull(s, &idx);
    if (idx != s.size() || v > 0xFFFFFFFFULL) return false;
    out = static_cast<std::uint32_t>(v);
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

}  // namespace

int main(int argc, char** argv) {
  atlantis::gi_reference::ReferenceRunOptions opts{};
#ifdef ATLANTIS_ASSET_CATALOG_PATH
  opts.catalogPath = ATLANTIS_ASSET_CATALOG_PATH;
#endif
#ifdef ATLANTIS_GIT_SHA
  opts.gitSha = ATLANTIS_GIT_SHA;
#endif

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
    } else if (arg == "--backend") {
      if (!requireValue(val)) return 2;
      opts.backend = val;
      opts.backendExplicit = true;
    } else if (arg == "--direct-mode") {
      if (!requireValue(val)) return 2;
      opts.directMode = val;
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
    } else if (arg == "--spp") {
      if (!requireValue(val) || !parseInt(val, opts.spp)) {
        std::cerr << "Invalid --spp\n";
        return 2;
      }
    } else if (arg == "--seed") {
      if (!requireValue(val) || !parseUint32(val, opts.seed)) {
        std::cerr << "Invalid --seed\n";
        return 2;
      }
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
    } else if (arg == "--threads") {
      if (!requireValue(val) || !parseInt(val, opts.threads) || opts.threads < 0) {
        std::cerr << "Invalid --threads\n";
        return 2;
      }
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

  atlantis::gi_reference::ReferenceRunSummary summary{};
  std::string err;
  if (!atlantis::gi_reference::runGiReference(opts, summary, err)) {
    std::cerr << "atlantis_gi_reference error: " << err << "\n";
    return 2;
  }

  std::cout << "Exported GI reference: " << summary.outputDir.string() << " input_id=" << summary.inputId
            << " valid_px=" << summary.primaryMaskPixels << " pure_metal_px=" << summary.pureMetalPixels
            << " tris=" << summary.triangleCount << " mean_Y=" << summary.meanLuminance
            << " red_wall_px=" << summary.redWallPixels << " tall_red_px=" << summary.tallBoxRedPixels
            << " short_green_px=" << summary.shortBoxGreenPixels << "\n";
  return 0;
}

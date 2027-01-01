#pragma once

#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <string>

#include "gi_reference_io.h"

namespace atlantis::gi_reference {

struct ReferenceRunOptions {
  std::string scene = "cornell";   // "cornell", "cornell_partition", or "mesh_room"
  bool sceneExplicit = false;
  std::string sceneGuid;           // Mutually exclusive with --scene
  std::filesystem::path catalogPath;
  std::string caseName;            // Defaults to scene name or scene-guid when empty
  std::string camera = "front";    // "front"/"offscreen_red" for built-in; "active" for catalog
  bool cameraExplicit = false;
  std::string backend = "analytic";  // "analytic" or "bvh"
  bool backendExplicit = false;
  std::string directMode = "area-mc";  // "area-mc" or "cornell-grid4"
  int width = 80;
  int height = 60;
  int spp = 1024;
  std::uint32_t seed = 20261220U;
  double lightScale = 1.0;
  double partitionThickness = -1.0;  // <0: 0 for cornell, 6/96 m for cornell_partition
  int threads = 0;                   // 0 = auto
  std::string gitSha = "unknown";
  std::filesystem::path outRoot;
};

struct ReferenceRunSummary {
  std::filesystem::path outputDir;
  std::string inputId;
  std::uint64_t primaryMaskPixels = 0;
  std::uint64_t pureMetalPixels = 0;
  std::uint64_t redWallPixels = 0;
  std::uint64_t tallBoxRedPixels = 0;
  std::uint64_t shortBoxGreenPixels = 0;
  std::size_t triangleCount = 0;
  double meanLuminance = 0.0;
};

// Runs the pure-CPU single-bounce reference (analytic Cornell or triangle BVH; zero Vulkan Device).
[[nodiscard]] bool runGiReference(const ReferenceRunOptions& opts, ReferenceRunSummary& outSummary,
                                  std::string& outError);

// Wave 21A compatibility alias forwarding to runGiReference().
[[nodiscard]] bool runAnalyticCornellReference(const ReferenceRunOptions& opts, ReferenceRunSummary& outSummary,
                                               std::string& outError);

}  // namespace atlantis::gi_reference

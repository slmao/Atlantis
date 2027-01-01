#pragma once

#include <cstdint>
#include <filesystem>
#include <string>

#include "gi_reference_io.h"

namespace atlantis::gi_reference {

struct ReferenceRunOptions {
  std::string scene = "cornell";   // "cornell" or "cornell_partition"
  std::string caseName;            // defaults to scene name when empty
  std::string camera = "front";    // "front" or "offscreen_red"
  std::string backend = "analytic";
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
  std::uint64_t redWallPixels = 0;
  std::uint64_t tallBoxRedPixels = 0;
  std::uint64_t shortBoxGreenPixels = 0;
  double meanLuminance = 0.0;
};

// Runs the pure-CPU single-bounce analytic Cornell reference (atlas = nullptr, deterministic per-pixel PRNG).
[[nodiscard]] bool runAnalyticCornellReference(const ReferenceRunOptions& opts, ReferenceRunSummary& outSummary,
                                               std::string& outError);

}  // namespace atlantis::gi_reference

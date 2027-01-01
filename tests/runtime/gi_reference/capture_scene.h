#pragma once

#include <cstdint>
#include <filesystem>
#include <optional>
#include <string>
#include <vector>

#include "gi_reference_io.h"

namespace atlantis::gi_reference {

enum class CaptureVariant : std::uint8_t {
  WDda,
  WRoma,
  SRoma,
  SAdapt,
  SDda,
};

struct CaptureRunOptions {
  std::string scene = "cornell";   // "cornell", "cornell_partition", or "mesh_room"
  bool sceneExplicit = false;
  std::string sceneGuid;           // Mutually exclusive with --scene
  std::filesystem::path catalogPath;
  std::string caseName;            // Defaults to scene name or scene-guid when empty
  std::string camera = "front";    // "front"/"offscreen_red" for built-in; "active" for catalog
  bool cameraExplicit = false;
  std::string variant = "S-ADAPT"; // W-DDA, W-ROMA, S-ROMA, S-ADAPT, S-DDA
  int width = 80;
  int height = 60;
  int frames = 32;
  std::vector<int> captureFrames;  // 1-indexed; defaults to {frames}
  double lightScale = 1.0;
  double partitionThickness = -1.0;
  bool diagnostics = false;
  bool alignment = false;
  bool alignmentOnly = false;
  std::string sequence = "static";  // "static" or "light-step"
  std::optional<float> constantFieldOverride;
  bool enableValidation = false;
  std::string gitSha = "unknown";
  std::filesystem::path shaderManifestPath;
  std::filesystem::path computeFixtureShaderDir;
  std::filesystem::path outRoot;
};

struct CaptureRunSummary {
  std::filesystem::path lastOutputDir;
  std::string inputId;
  std::uint32_t romaResolution = 0;
  std::uint32_t surfaceRecordCount = 0;
  std::uint32_t activeSurfels = 0;
  std::uint32_t surfelOverflow = 0;
  std::uint64_t wsCoveredPixels = 0;
  double lastMeanLuminance = 0.0;
  std::optional<AlignmentDiffReport> alignmentReport;
};

[[nodiscard]] bool parseCaptureVariant(std::string_view text, CaptureVariant& out) noexcept;
[[nodiscard]] std::string_view captureVariantName(CaptureVariant v) noexcept;
[[nodiscard]] bool parseCaptureFrameList(std::string_view spec, int maxFrames, std::vector<int>& outFrames,
                                         std::string& outError);

[[nodiscard]] bool runGpuCapture(const CaptureRunOptions& opts, CaptureRunSummary& outSummary, std::string& outError);
[[nodiscard]] bool runCornellGpuCapture(const CaptureRunOptions& opts, CaptureRunSummary& outSummary,
                                        std::string& outError);

}  // namespace atlantis::gi_reference

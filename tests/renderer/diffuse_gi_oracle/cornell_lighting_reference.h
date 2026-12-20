#pragma once

#include <array>
#include <cstdint>
#include <vector>

#include "cornell_scene.h"

namespace atlantis::diffuse_gi_oracle {

// Packed RGBA16F helper for GPU surface-map upload parity and FP16 invariant testing.
[[nodiscard]] std::uint16_t floatToHalf(float value) noexcept;
[[nodiscard]] float halfToFloat(std::uint16_t bits) noexcept;

struct SurfaceRadianceAtlas {
  int resolution = 32;  // 32 or 64 per rectangle face
  int surfaceCount = 0;
  std::vector<Vec3> linearTexels;  // [surfaceId * resolution * resolution + v * resolution + u]

  [[nodiscard]] Vec3 sample(int surfaceId, double u, double v) const noexcept;
  [[nodiscard]] std::vector<std::uint16_t> packRgba16f(double intensityScale = 1.0) const;
};

struct CornellRegionMeans {
  Vec3 tallBoxRedFace{};
  Vec3 shortBoxGreenFace{};
  Vec3 backWall{};
  Vec3 floor{};
  Vec3 ceiling{};
  int tallBoxRedPixels = 0;
  int shortBoxGreenPixels = 0;
  int backWallPixels = 0;
  int floorPixels = 0;
  int ceilingPixels = 0;
  int redWallPixels = 0;
};

struct CornellReferenceBuffers {
  int width = 0;
  int height = 0;
  int spp = 0;
  std::uint32_t seed = 0;
  std::vector<Vec3> direct;
  std::vector<Vec3> giOnly;
  std::vector<float> depth;
  std::vector<Vec3> worldNormal;
  std::vector<std::int32_t> surfaceId;
  CornellRegionMeans giRegionMeans{};
};

struct EnergyInvariantReport {
  double constantRelErrFp32 = 0.0;
  double constantRelErrFp16 = 0.0;
  double blackMaxAbs = 0.0;
  int nonFiniteCount = 0;
};

[[nodiscard]] Vec3 evaluateAreaLightDirectIrradiance(const CornellScene& scene, Vec3 p, Vec3 normal) noexcept;
[[nodiscard]] Vec3 evaluateSurfaceDirectExitant(const CornellScene& scene, int surfaceId, Vec3 p) noexcept;
[[nodiscard]] SurfaceRadianceAtlas buildCornellSurfaceRadianceAtlas(const CornellScene& scene, int resolution = 32);
[[nodiscard]] EnergyInvariantReport verifyConstantAndBlackInvariants(int sampleAxes = 16);
[[nodiscard]] CornellReferenceBuffers renderCornellSingleBounceReference(const CornellScene& scene,
                                                                         const CornellCamera& camera, int width,
                                                                         int height, int spp, std::uint32_t seed,
                                                                         const SurfaceRadianceAtlas* atlas = nullptr);

}  // namespace atlantis::diffuse_gi_oracle

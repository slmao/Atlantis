#pragma once

#include <array>
#include <cstdint>
#include <optional>
#include <string>
#include <vector>

#include "cornell_scene.h"
#include "gi_reference_io.h"
#include "triangle_bvh.h"

namespace atlantis::gi_reference {

enum class TriangleDirectMode : std::uint8_t {
  AreaMc = 0,       // Per-sample independent uniform area-light MC integration (general scenes)
  CornellGrid4 = 1, // Deterministic 4x4 stratified area-light grid (B-03 Cornell cross-validation)
};

struct TriangleMaterial {
  Vec3d linearAlbedo{0.73, 0.73, 0.73};  // Already includes (1 - metallic) under representative_lambert_v1
  bool pureMetal = false;                // metallic > 0.95: occluder only, zero diffuse bounce, mask bit2 clear
  bool doubleSided = false;
};

struct TriangleDirectionalLight {
  Vec3d direction{0.0, -1.0, 0.0};  // Unit travel direction; light arrives from -direction
  Vec3d color{1.0, 1.0, 1.0};
  double intensity = 0.0;
};

struct TrianglePointLight {
  Vec3d position{};
  double range = 0.0;
  Vec3d color{1.0, 1.0, 1.0};
  double intensity = 0.0;
};

struct TriangleAreaLight {
  Vec3d center{};
  Vec3d u{1.0, 0.0, 0.0};
  Vec3d v{0.0, 0.0, 1.0};
  Vec3d normal{0.0, -1.0, 0.0};
  double halfU = 0.0;
  double halfV = 0.0;
  Vec3d radiance{};
  double range = 1024.0;
  bool twoSided = false;
  std::int32_t emitterSurfaceId = -1;  // Optional surface ID whose overlapping patch is primary-only emitter

  [[nodiscard]] double area() const noexcept { return 4.0 * halfU * halfV; }
  [[nodiscard]] bool containsEmitterPoint(std::int32_t surfaceId, Vec3d p, double eps = 0.02) const noexcept;
};

struct TriangleCamera {
  Vec3d eye{};
  Vec3d right{1.0, 0.0, 0.0};
  Vec3d up{0.0, 1.0, 0.0};
  Vec3d forward{0.0, 0.0, -1.0};
  double fovYRad = 0.7853981633974483;
  double nearZ = 0.05;
  double farZ = 100.0;
  std::array<float, 16> viewMatrix{};
  std::array<float, 16> projectionMatrix{};

  [[nodiscard]] Vec3d generateRay(double u, double v, double aspect) const noexcept;
};

struct TriangleSceneData {
  std::vector<TrianglePrimitive> triangles;
  std::vector<TriangleMaterial> materials;
  std::vector<TriangleDirectionalLight> directionalLights;
  std::vector<TrianglePointLight> pointLights;
  std::vector<TriangleAreaLight> areaLights;
  std::optional<RegionIds> regionIds;
  std::size_t skippedZeroAreaTriangles = 0;
};

struct TriangleRenderBuffers {
  int width = 0;
  int height = 0;
  std::vector<float> giRgb;       // W*H*3
  std::vector<float> directRgb;   // W*H*3
  std::vector<float> depthM;      // W*H
  std::vector<float> normalRgb;   // W*H*3
  std::vector<std::int32_t> surfaceIds;  // W*H
  std::vector<std::uint8_t> mask;        // W*H
  std::uint64_t primaryMaskPixels = 0;
  std::uint64_t pureMetalPixels = 0;
  double meanLuminance = 0.0;
};

[[nodiscard]] TriangleCamera makeTriangleCameraFromCornell(const atlantis::diffuse_gi_oracle::CornellCamera& cam,
                                                           int width, int height) noexcept;

// Converts a canonical CornellScene (with optional thin partition) into TriangleSceneData with verified CCW winding.
[[nodiscard]] TriangleSceneData triangulateCornellScene(const atlantis::diffuse_gi_oracle::CornellScene& scene,
                                                        double lightScale = 1.0);

// Deterministic canonical geometry digest over world-space triangles and materials (pre-voxelization).
[[nodiscard]] std::string computeTriangleGeometryDigest(const TriangleSceneData& scene);

// Evaluates single-point linear direct exitant radiance L_direct(y) = albedo(y) * E_direct(y) / pi.
[[nodiscard]] Vec3d evaluateTriangleDirectExitant(const TriangleBvh& bvh, const TriangleSceneData& scene,
                                                  const TriangleHit& hit, Vec3d hitPos, Vec3d shadingNormal,
                                                  TriangleDirectMode mode, double uSample, double vSample) noexcept;

// Deterministic tile-parallel single-bounce diffuse indirect renderer (FP64 accumulation -> FP32).
[[nodiscard]] bool renderTriangleSingleBounceReference(const TriangleBvh& bvh, const TriangleSceneData& scene,
                                                       const TriangleCamera& camera, int width, int height, int spp,
                                                       std::uint32_t seed, TriangleDirectMode directMode, int threads,
                                                       TriangleRenderBuffers& outBuffers, std::string& outError);

// Renders exact primary-hit surface IDs for alignment comparison against GPU unlit ID replay.
[[nodiscard]] std::vector<std::int32_t> renderTriangleSurfaceIds(const TriangleBvh& bvh, const TriangleCamera& camera,
                                                                 int width, int height);

}  // namespace atlantis::gi_reference

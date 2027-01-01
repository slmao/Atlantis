#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <limits>
#include <span>
#include <string>
#include <vector>

#include "cornell_scene.h"

namespace atlantis::gi_reference {

using Vec3d = atlantis::diffuse_gi_oracle::Vec3;

struct Aabb3d {
  Vec3d bmin{std::numeric_limits<double>::infinity(), std::numeric_limits<double>::infinity(),
             std::numeric_limits<double>::infinity()};
  Vec3d bmax{-std::numeric_limits<double>::infinity(), -std::numeric_limits<double>::infinity(),
             -std::numeric_limits<double>::infinity()};

  void expand(Vec3d p) noexcept;
  void expand(const Aabb3d& other) noexcept;
  [[nodiscard]] bool valid() const noexcept;
  [[nodiscard]] int longestAxis() const noexcept;
};

struct TrianglePrimitive {
  Vec3d p0{};
  Vec3d p1{};
  Vec3d p2{};
  Vec3d geomNormal{};  // Unit world-space geometric normal matching (p1-p0)x(p2-p0)
  std::uint32_t primitiveId = 0;
  std::uint32_t instanceId = 0;
  std::int32_t surfaceId = -1;
  std::uint32_t materialIndex = 0;
  std::uint32_t sourceIndexOffset = 0;  // Starting index offset in source mesh for diagnostics
  bool doubleSided = false;

  [[nodiscard]] Aabb3d bounds() const noexcept;
  [[nodiscard]] Vec3d centroid() const noexcept;
};

struct TriangleHit {
  double t = std::numeric_limits<double>::infinity();
  double u = 0.0;  // Barycentric weight for p1
  double v = 0.0;  // Barycentric weight for p2
  std::uint32_t primitiveId = 0;
  std::uint32_t instanceId = 0;
  std::int32_t surfaceId = -1;
  std::uint32_t materialIndex = 0;
  Vec3d geomNormal{};
  bool frontFace = true;
  bool doubleSided = false;

  [[nodiscard]] bool hit() const noexcept { return std::isfinite(t) && surfaceId >= 0; }
};

struct TriangleBuildStats {
  std::size_t inputTriangles = 0;
  std::size_t builtTriangles = 0;
  std::size_t skippedZeroAreaTriangles = 0;
  std::size_t nodeCount = 0;
  std::size_t maxDepth = 0;
};

// Transforms indexed local positions by column-major 4x4 world matrix, repairing winding on det < 0.
// Rejects non-finite inputs, singular transforms (|det| <= 1e-12), or out-of-range indices.
[[nodiscard]] bool appendTransformedTriangles(const std::array<float, 16>& worldMatrix,
                                              std::span<const std::array<float, 3>> localPositions,
                                              std::span<const std::uint32_t> indices, std::uint32_t instanceId,
                                              std::int32_t surfaceId, std::uint32_t materialIndex, bool doubleSided,
                                              std::vector<TrianglePrimitive>& outTriangles,
                                              std::size_t& outSkippedZeroArea, std::string& outError);

// Scale-aware geometric-normal ray origin offset (independent of voxel size).
[[nodiscard]] Vec3d offsetRayOrigin(Vec3d point, Vec3d geomNormal, double sideSign = 1.0) noexcept;

// Pure C++20 FP64 median-split static-triangle BVH with watertight intersection (Spec 0370 R1).
class TriangleBvh {
 public:
  static constexpr std::size_t kMaxLeafSize = 8U;

  [[nodiscard]] bool build(std::span<const TrianglePrimitive> inputTriangles, std::string& outError);

  [[nodiscard]] bool empty() const noexcept { return triangles_.empty(); }
  [[nodiscard]] const TriangleBuildStats& stats() const noexcept { return stats_; }
  [[nodiscard]] const Aabb3d& worldBounds() const noexcept { return worldBounds_; }
  [[nodiscard]] std::span<const TrianglePrimitive> triangles() const noexcept { return triangles_; }

  // Closest intersection strictly within (tMin, tMax); deterministic primitiveId tie-breaker.
  [[nodiscard]] TriangleHit closestHit(Vec3d origin, Vec3d dir, double tMin = 0.0,
                                       double tMax = std::numeric_limits<double>::infinity()) const noexcept;

  // Shadow any-hit strictly enforcing tMin < t < tMax (never treats geometry behind light as occluding).
  [[nodiscard]] bool occluded(Vec3d origin, Vec3d dir, double tMin, double tMax) const noexcept;

  // Linear brute-force oracle sharing identical watertight primitive test and tie-break rule (for B-01).
  [[nodiscard]] TriangleHit closestHitBruteForce(Vec3d origin, Vec3d dir, double tMin = 0.0,
                                                 double tMax = std::numeric_limits<double>::infinity()) const noexcept;
  [[nodiscard]] bool occludedBruteForce(Vec3d origin, Vec3d dir, double tMin, double tMax) const noexcept;

 private:
  struct Node {
    Aabb3d bounds{};
    std::uint32_t left = 0;   // Internal: left child index; Leaf: start index in primIndices_
    std::uint32_t right = 0;  // Internal: right child index; Leaf: 0
    std::uint32_t count = 0;  // 0 = internal node, >0 = leaf primitive count
  };

  std::uint32_t buildNode(std::size_t start, std::size_t end, std::size_t depth);

  std::vector<TrianglePrimitive> triangles_;
  std::vector<std::uint32_t> primIndices_;
  std::vector<Node> nodes_;
  Aabb3d worldBounds_{};
  TriangleBuildStats stats_{};
};

}  // namespace atlantis::gi_reference

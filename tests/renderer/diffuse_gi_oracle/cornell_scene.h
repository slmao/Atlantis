#pragma once

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <limits>
#include <vector>

namespace atlantis::diffuse_gi_oracle {

inline constexpr double kPi = 3.14159265358979323846;
inline constexpr double kRoomHalf = 2.775;
inline constexpr double kBomHalf = 3.0;
inline constexpr int kCanonicalSurfaceCount = 17;

struct Vec3 {
  double x = 0.0;
  double y = 0.0;
  double z = 0.0;

  Vec3 operator+(Vec3 v) const noexcept { return {x + v.x, y + v.y, z + v.z}; }
  Vec3 operator-(Vec3 v) const noexcept { return {x - v.x, y - v.y, z - v.z}; }
  Vec3 operator*(double k) const noexcept { return {x * k, y * k, z * k}; }
  Vec3 operator*(Vec3 v) const noexcept { return {x * v.x, y * v.y, z * v.z}; }
  [[nodiscard]] double dot(Vec3 v) const noexcept { return x * v.x + y * v.y + z * v.z; }
  [[nodiscard]] Vec3 cross(Vec3 v) const noexcept {
    return {y * v.z - z * v.y, z * v.x - x * v.z, x * v.y - y * v.x};
  }
  [[nodiscard]] double norm1() const noexcept { return std::abs(x) + std::abs(y) + std::abs(z); }
  [[nodiscard]] double lengthSq() const noexcept { return dot(*this); }
  [[nodiscard]] double length() const noexcept { return std::sqrt(lengthSq()); }
  [[nodiscard]] Vec3 normalized() const noexcept {
    const double len = length();
    return len > 0.0 ? (*this) * (1.0 / len) : Vec3{};
  }
  [[nodiscard]] double at(int i) const noexcept { return i == 0 ? x : (i == 1 ? y : z); }
};

struct CornellRect {
  Vec3 center;
  Vec3 u;
  Vec3 v;
  Vec3 normal;  // Inward-facing shading normal for room walls, outward-facing for boxes.
  double halfU = 0.0;
  double halfV = 0.0;
  Vec3 albedo{0.73, 0.73, 0.73};
  int surfaceId = -1;

  [[nodiscard]] double intersect(Vec3 origin, Vec3 dir, double* outU = nullptr, double* outV = nullptr) const noexcept;
  [[nodiscard]] bool overlapsVoxel(Vec3 voxelCenter, double voxelHalf) const noexcept;
};

struct CornellBox {
  double x = 0.0;
  double z = 0.0;
  double height = 0.0;
  double yawRad = 0.0;

  [[nodiscard]] Vec3 u() const noexcept { return {std::cos(yawRad), 0.0, std::sin(yawRad)}; }
  [[nodiscard]] Vec3 v() const noexcept { return {-std::sin(yawRad), 0.0, std::cos(yawRad)}; }
  [[nodiscard]] Vec3 center() const noexcept { return {x, -kRoomHalf + 0.5 * height, z}; }
  [[nodiscard]] bool paddedInside(Vec3 p, double pad = 0.2) const noexcept;
};

struct CornellAreaLight {
  Vec3 center{0.0, 2.765, 0.0};
  Vec3 u{1.0, 0.0, 0.0};
  Vec3 v{0.0, 0.0, 1.0};
  Vec3 normal{0.0, -1.0, 0.0};
  double halfU = 0.65;
  double halfV = 0.525;
  Vec3 radiance{18.0, 18.0, 18.0};

  [[nodiscard]] double area() const noexcept { return 4.0 * halfU * halfV; }
  [[nodiscard]] bool containsCeilingPoint(Vec3 p, double eps = 0.02) const noexcept;
};

struct CornellCamera {
  Vec3 eye;
  Vec3 target;
  Vec3 up{0.0, 1.0, 0.0};
  double fovYRad = 0.7853981633974483;
  double nearZ = 0.05;
  double farZ = 30.0;

  [[nodiscard]] Vec3 generateRay(double u, double v, double aspect) const noexcept;
  [[nodiscard]] std::array<float, 16> viewMatrix() const noexcept;
  [[nodiscard]] std::array<float, 16> projectionMatrix(double aspect) const noexcept;
};

struct RayHit {
  double t = std::numeric_limits<double>::infinity();
  int surfaceId = -1;
  double localU = 0.0;  // Normalized [0, 1] across [-halfU, +halfU]
  double localV = 0.0;  // Normalized [0, 1] across [-halfV, +halfV]
  [[nodiscard]] bool hit() const noexcept { return std::isfinite(t) && surfaceId >= 0; }
};

struct CornellScene {
  std::vector<CornellRect> rects;
  std::array<CornellBox, 2> boxes{};
  CornellAreaLight light{};
  CornellCamera camFront{};
  CornellCamera camOffscreenRed{};
  int redWallId = -1;
  int greenWallId = -1;
  int ceilingId = -1;
  int floorId = -1;
  int backWallId = -1;
  int tallBoxRedFacingId = -1;
  int tallBoxGreenFacingId = -1;
  int shortBoxGreenFacingId = -1;

  [[nodiscard]] RayHit intersect(Vec3 origin, Vec3 dir, double tMin = 1e-6) const noexcept;
  [[nodiscard]] bool occluded(Vec3 origin, Vec3 dir, double maxT) const noexcept;
  [[nodiscard]] bool inBoxGuardBand(Vec3 p, double pad = 0.2) const noexcept;
};

[[nodiscard]] CornellScene makeCanonicalCornellScene(double thinPartitionThickness = 0.0);

// Spec 0381/0383/0391 (P2-2): Bound total bounce-origin displacement <= 0.25 * openDist and restrict
// cosine-weighted seam pullback strictly to geometric boundaries/creases (never flat interior hits).
[[nodiscard]] inline Vec3 offsetPrimaryBounceOrigin(Vec3 point, Vec3 geomNormal, Vec3 incomingRayDir,
                                                    double primaryT, double primaryTMin = 0.0,
                                                    bool nearSeam = false) noexcept {
  const double maxCoord = std::max({1.0, std::abs(point.x), std::abs(point.y), std::abs(point.z)});
  const double epsN = 1e-6 + 64.0 * std::numeric_limits<double>::epsilon() * maxCoord;
  const double openDist = std::max(primaryT - std::max(primaryTMin, 0.0), 0.0);
  const double cosInc = std::clamp(-incomingRayDir.dot(geomNormal), 0.0, 1.0);
  const double back = nearSeam ? std::min(1e-4 * cosInc, 0.25 * openDist) : 0.0;
  Vec3 delta = geomNormal * epsN - incomingRayDir * back;
  if (openDist > 0.0) {
    const double maxDisp = 0.25 * openDist;
    const double dLen = delta.length();
    if (dLen > maxDisp) {
      delta = delta * (maxDisp / dLen);
    }
  }
  return point + delta;
}

}  // namespace atlantis::diffuse_gi_oracle

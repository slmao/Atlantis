#include "triangle_bvh.h"

#include <algorithm>
#include <cmath>
#include <limits>
#include <numeric>

namespace atlantis::gi_reference {

namespace {

constexpr double kZeroAreaCrossSqEps = 1e-24;
constexpr double kSingularDetEps = 1e-12;
constexpr double kSlabRelEps = 1e-12;
constexpr double kSlabAbsEps = 1e-15;

bool isFiniteVec3(Vec3d v) noexcept {
  return std::isfinite(v.x) && std::isfinite(v.y) && std::isfinite(v.z);
}

// Precomputed Woop-Benthin-Wald watertight ray projection in FP64.
struct WatertightRay {
  Vec3d origin{};
  Vec3d dir{};
  int kx = 0;
  int ky = 1;
  int kz = 2;
  double sx = 0.0;
  double sy = 0.0;
  double sz = 0.0;
  bool valid = false;
};

WatertightRay makeWatertightRay(Vec3d origin, Vec3d dir) noexcept {
  WatertightRay r{};
  if (!isFiniteVec3(origin) || !isFiniteVec3(dir)) return r;
  const double ax = std::abs(dir.x);
  const double ay = std::abs(dir.y);
  const double az = std::abs(dir.z);
  const double maxA = std::max({ax, ay, az});
  if (!(maxA > std::numeric_limits<double>::min() * 1e6)) return r;

  r.origin = origin;
  r.dir = dir;
  if (ax >= ay && ax >= az) r.kz = 0;
  else if (ay >= az) r.kz = 1;
  else r.kz = 2;

  r.kx = (r.kz + 1) % 3;
  r.ky = (r.kx + 1) % 3;
  if (dir.at(r.kz) < 0.0) std::swap(r.kx, r.ky);

  r.sz = 1.0 / dir.at(r.kz);
  r.sx = dir.at(r.kx) * r.sz;
  r.sy = dir.at(r.ky) * r.sz;
  if (!std::isfinite(r.sz) || !std::isfinite(r.sx) || !std::isfinite(r.sy)) return r;
  r.valid = true;
  return r;
}

bool intersectTriangleWatertight(const WatertightRay& ray, const TrianglePrimitive& tri, double tMin, double tMax,
                                 double& outT, double& outU, double& outV) noexcept {
  const Vec3d a = tri.p0 - ray.origin;
  const Vec3d b = tri.p1 - ray.origin;
  const Vec3d c = tri.p2 - ray.origin;

  const double az = a.at(ray.kz);
  const double bz = b.at(ray.kz);
  const double cz = c.at(ray.kz);

  const double ax = a.at(ray.kx) - ray.sx * az;
  const double ay = a.at(ray.ky) - ray.sy * az;
  const double bx = b.at(ray.kx) - ray.sx * bz;
  const double by = b.at(ray.ky) - ray.sy * bz;
  const double cx = c.at(ray.kx) - ray.sx * cz;
  const double cy = c.at(ray.ky) - ray.sy * cz;

  // Shared edge (e.g. B-C) evaluates identical coordinates in adjacent triangles -> watertight.
  const double uEdge = cx * by - cy * bx;
  const double vEdge = ax * cy - ay * cx;
  const double wEdge = bx * ay - by * ax;

  if ((uEdge < 0.0 || vEdge < 0.0 || wEdge < 0.0) && (uEdge > 0.0 || vEdge > 0.0 || wEdge > 0.0)) {
    return false;
  }

  const double det = uEdge + vEdge + wEdge;
  if (det == 0.0) return false;

  const double tScaled = uEdge * (ray.sz * az) + vEdge * (ray.sz * bz) + wEdge * (ray.sz * cz);
  const double invDet = 1.0 / det;
  const double t = tScaled * invDet;
  if (!(t > tMin && t < tMax)) return false;

  outT = t;
  outU = vEdge * invDet;
  outV = wEdge * invDet;
  return true;
}

// Conservative FP64 slab test: outward endpoint margins guarantee BVH never drops valid brute-force hits.
bool intersectAabb(const Aabb3d& box, Vec3d origin, Vec3d dir, double tMin, double tMax, double& outTNear) noexcept {
  double nearT = tMin;
  double farT = tMax;
  for (int axis = 0; axis < 3; ++axis) {
    const double o = origin.at(axis);
    const double d = dir.at(axis);
    const double b0 = box.bmin.at(axis);
    const double b1 = box.bmax.at(axis);
    if (d == 0.0) {
      const double pad = kSlabRelEps * std::max({1.0, std::abs(b0), std::abs(b1)}) + kSlabAbsEps;
      if (o < b0 - pad || o > b1 + pad) return false;
      continue;
    }
    const double invD = 1.0 / d;
    if (!std::isfinite(invD)) return true;  // Fall back to exact primitive test on extreme subnormal components.
    double t0 = (b0 - o) * invD;
    double t1 = (b1 - o) * invD;
    if (t0 > t1) std::swap(t0, t1);
    t0 -= kSlabRelEps * std::abs(t0) + kSlabAbsEps;
    t1 += kSlabRelEps * std::abs(t1) + kSlabAbsEps;
    nearT = std::max(nearT, t0);
    farT = std::min(farT, t1);
    if (nearT > farT) return false;
  }
  if (farT < tMin || nearT > tMax) return false;
  outTNear = nearT;
  return true;
}

// Strict total order on (t, primitiveId) so BVH and brute-force results are permutation- and traversal-invariant.
bool isBetterHit(double t, std::uint32_t primId, const TriangleHit& best) noexcept {
  if (!best.hit()) return true;
  if (t < best.t) return true;
  if (t == best.t && primId < best.primitiveId) return true;
  return false;
}

TriangleHit makeHit(const TrianglePrimitive& tri, Vec3d dir, double t, double u, double v) noexcept {
  return TriangleHit{
      .t = t,
      .u = u,
      .v = v,
      .primitiveId = tri.primitiveId,
      .instanceId = tri.instanceId,
      .surfaceId = tri.surfaceId,
      .materialIndex = tri.materialIndex,
      .geomNormal = tri.geomNormal,
      .frontFace = (dir.dot(tri.geomNormal) < 0.0),
      .doubleSided = tri.doubleSided,
  };
}

}  // namespace

void Aabb3d::expand(Vec3d p) noexcept {
  bmin.x = std::min(bmin.x, p.x);
  bmin.y = std::min(bmin.y, p.y);
  bmin.z = std::min(bmin.z, p.z);
  bmax.x = std::max(bmax.x, p.x);
  bmax.y = std::max(bmax.y, p.y);
  bmax.z = std::max(bmax.z, p.z);
}

void Aabb3d::expand(const Aabb3d& other) noexcept {
  if (!other.valid()) return;
  expand(other.bmin);
  expand(other.bmax);
}

bool Aabb3d::valid() const noexcept {
  return bmin.x <= bmax.x && bmin.y <= bmax.y && bmin.z <= bmax.z && isFiniteVec3(bmin) && isFiniteVec3(bmax);
}

int Aabb3d::longestAxis() const noexcept {
  const double dx = bmax.x - bmin.x;
  const double dy = bmax.y - bmin.y;
  const double dz = bmax.z - bmin.z;
  if (dx >= dy && dx >= dz) return 0;
  if (dy >= dz) return 1;
  return 2;
}

Aabb3d TrianglePrimitive::bounds() const noexcept {
  Aabb3d b{};
  b.expand(p0);
  b.expand(p1);
  b.expand(p2);
  return b;
}

Vec3d TrianglePrimitive::centroid() const noexcept {
  return (p0 + p1 + p2) * (1.0 / 3.0);
}

bool appendTransformedTriangles(const std::array<float, 16>& worldMatrix,
                                std::span<const std::array<float, 3>> localPositions,
                                std::span<const std::uint32_t> indices, std::uint32_t instanceId,
                                std::int32_t surfaceId, std::uint32_t materialIndex, bool doubleSided,
                                std::vector<TrianglePrimitive>& outTriangles, std::size_t& outSkippedZeroArea,
                                std::string& outError) {
  for (float m : worldMatrix) {
    if (!std::isfinite(m)) {
      outError = "Non-finite element in instance worldMatrix";
      return false;
    }
  }
  // Column-major 3x3 determinant checks singular transforms and negative-det winding inversion.
  const double m00 = worldMatrix[0], m10 = worldMatrix[1], m20 = worldMatrix[2];
  const double m01 = worldMatrix[4], m11 = worldMatrix[5], m21 = worldMatrix[6];
  const double m02 = worldMatrix[8], m12 = worldMatrix[9], m22 = worldMatrix[10];
  const double det =
      m00 * (m11 * m22 - m12 * m21) - m01 * (m10 * m22 - m12 * m20) + m02 * (m10 * m21 - m11 * m20);
  if (!std::isfinite(det) || std::abs(det) <= kSingularDetEps) {
    outError = "Singular worldMatrix (|det| <= 1e-12) on instance " + std::to_string(instanceId);
    return false;
  }
  const bool flipWinding = (det < 0.0);

  if ((indices.size() % 3U) != 0U) {
    outError = "Index count is not divisible by 3 on instance " + std::to_string(instanceId);
    return false;
  }
  if (outTriangles.size() + indices.size() / 3U > 100'000'000U) {
    outError = "Triangle buffer size overflow";
    return false;
  }

  auto xform = [&](const std::array<float, 3>& p) -> Vec3d {
    const double x = static_cast<double>(p[0]);
    const double y = static_cast<double>(p[1]);
    const double z = static_cast<double>(p[2]);
    return Vec3d{
        m00 * x + m01 * y + m02 * z + static_cast<double>(worldMatrix[12]),
        m10 * x + m11 * y + m12 * z + static_cast<double>(worldMatrix[13]),
        m20 * x + m21 * y + m22 * z + static_cast<double>(worldMatrix[14]),
    };
  };

  std::vector<TrianglePrimitive> staged;
  staged.reserve(indices.size() / 3U);
  std::size_t localSkipped = 0U;

  for (std::size_t i = 0; i < indices.size(); i += 3U) {
    const std::uint32_t i0 = indices[i + 0U];
    const std::uint32_t i1 = indices[i + 1U];
    const std::uint32_t i2 = indices[i + 2U];
    if (i0 >= localPositions.size() || i1 >= localPositions.size() || i2 >= localPositions.size()) {
      outError = "Out-of-range triangle index at offset " + std::to_string(i);
      return false;
    }
    Vec3d v0 = xform(localPositions[i0]);
    Vec3d v1 = xform(localPositions[i1]);
    Vec3d v2 = xform(localPositions[i2]);
    if (!isFiniteVec3(v0) || !isFiniteVec3(v1) || !isFiniteVec3(v2)) {
      outError = "Non-finite vertex position at index offset " + std::to_string(i);
      return false;
    }
    if (flipWinding) std::swap(v1, v2);

    const Vec3d crossN = (v1 - v0).cross(v2 - v0);
    const double lenSq = crossN.lengthSq();
    if (!std::isfinite(lenSq) || lenSq <= kZeroAreaCrossSqEps) {
      ++localSkipped;
      continue;
    }
    const Vec3d geomN = crossN * (1.0 / std::sqrt(lenSq));

    TrianglePrimitive tri{};
    tri.p0 = v0;
    tri.p1 = v1;
    tri.p2 = v2;
    tri.geomNormal = geomN;
    tri.primitiveId = static_cast<std::uint32_t>(outTriangles.size() + staged.size());
    tri.instanceId = instanceId;
    tri.surfaceId = surfaceId;
    tri.materialIndex = materialIndex;
    tri.sourceIndexOffset = static_cast<std::uint32_t>(i);
    tri.doubleSided = doubleSided;
    staged.push_back(tri);
  }
  outTriangles.insert(outTriangles.end(), staged.begin(), staged.end());
  outSkippedZeroArea += localSkipped;
  return true;
}

Vec3d offsetRayOrigin(Vec3d point, Vec3d geomNormal, double sideSign) noexcept {
  const double maxCoord = std::max({1.0, std::abs(point.x), std::abs(point.y), std::abs(point.z)});
  const double eps = 1e-6 + 64.0 * std::numeric_limits<double>::epsilon() * maxCoord;
  return point + geomNormal * (sideSign * eps);
}

bool TriangleBvh::build(std::span<const TrianglePrimitive> inputTriangles, std::string& outError) {
  triangles_.clear();
  primIndices_.clear();
  nodes_.clear();
  worldBounds_ = {};
  stats_ = {};
  stats_.inputTriangles = inputTriangles.size();

  triangles_.reserve(inputTriangles.size());
  for (std::size_t i = 0; i < inputTriangles.size(); ++i) {
    TrianglePrimitive tri = inputTriangles[i];
    if (!isFiniteVec3(tri.p0) || !isFiniteVec3(tri.p1) || !isFiniteVec3(tri.p2)) {
      outError = "Non-finite triangle vertex at input index " + std::to_string(i);
      return false;
    }
    const Vec3d cr = (tri.p1 - tri.p0).cross(tri.p2 - tri.p0);
    const double lenSq = cr.lengthSq();
    if (!std::isfinite(lenSq) || lenSq <= kZeroAreaCrossSqEps) {
      ++stats_.skippedZeroAreaTriangles;
      continue;
    }
    tri.geomNormal = cr * (1.0 / std::sqrt(lenSq));
    triangles_.push_back(tri);
    worldBounds_.expand(tri.bounds());
  }

  stats_.builtTriangles = triangles_.size();
  if (triangles_.empty()) return true;

  primIndices_.resize(triangles_.size());
  std::iota(primIndices_.begin(), primIndices_.end(), 0U);
  nodes_.reserve(triangles_.size() * 2U);
  static_cast<void>(buildNode(0U, primIndices_.size(), 1U));
  stats_.nodeCount = nodes_.size();
  return true;
}

std::uint32_t TriangleBvh::buildNode(std::size_t start, std::size_t end, std::size_t depth) {
  stats_.maxDepth = std::max(stats_.maxDepth, depth);
  const std::uint32_t nodeIdx = static_cast<std::uint32_t>(nodes_.size());
  nodes_.push_back(Node{});

  Aabb3d geomBox{};
  Aabb3d centroidBox{};
  for (std::size_t i = start; i < end; ++i) {
    const auto& tri = triangles_[primIndices_[i]];
    geomBox.expand(tri.bounds());
    centroidBox.expand(tri.centroid());
  }
  nodes_[nodeIdx].bounds = geomBox;

  const std::size_t count = end - start;
  if (count <= kMaxLeafSize) {
    nodes_[nodeIdx].left = static_cast<std::uint32_t>(start);
    nodes_[nodeIdx].right = 0U;
    nodes_[nodeIdx].count = static_cast<std::uint32_t>(count);
    return nodeIdx;
  }

  const int axis = centroidBox.longestAxis();
  const double span = centroidBox.bmax.at(axis) - centroidBox.bmin.at(axis);
  const std::size_t mid = start + count / 2U;

  if (span > 1e-12) {
    std::nth_element(primIndices_.begin() + static_cast<std::ptrdiff_t>(start),
                     primIndices_.begin() + static_cast<std::ptrdiff_t>(mid),
                     primIndices_.begin() + static_cast<std::ptrdiff_t>(end),
                     [&](std::uint32_t a, std::uint32_t b) {
                       const double ca = triangles_[a].centroid().at(axis);
                       const double cb = triangles_[b].centroid().at(axis);
                       if (ca != cb) return ca < cb;
                       return triangles_[a].primitiveId < triangles_[b].primitiveId;
                     });
  } else {
    // Degenerate centroid box: deterministic split by primitiveId.
    std::nth_element(primIndices_.begin() + static_cast<std::ptrdiff_t>(start),
                     primIndices_.begin() + static_cast<std::ptrdiff_t>(mid),
                     primIndices_.begin() + static_cast<std::ptrdiff_t>(end),
                     [&](std::uint32_t a, std::uint32_t b) {
                       return triangles_[a].primitiveId < triangles_[b].primitiveId;
                     });
  }

  const std::uint32_t leftChild = buildNode(start, mid, depth + 1U);
  const std::uint32_t rightChild = buildNode(mid, end, depth + 1U);
  nodes_[nodeIdx].left = leftChild;
  nodes_[nodeIdx].right = rightChild;
  nodes_[nodeIdx].count = 0U;
  return nodeIdx;
}

TriangleHit TriangleBvh::closestHit(Vec3d origin, Vec3d dir, double tMin, double tMax) const noexcept {
  TriangleHit best{};
  if (nodes_.empty() || !(tMax > tMin)) return best;
  const WatertightRay ray = makeWatertightRay(origin, dir);
  if (!ray.valid) return best;

  double rootNear = 0.0;
  if (!intersectAabb(nodes_[0].bounds, origin, dir, tMin, tMax, rootNear)) return best;

  std::array<std::uint32_t, 128> stack{};
  std::size_t sp = 0U;
  stack[sp++] = 0U;

  double bestTMax = tMax;
  while (sp > 0U) {
    const Node& node = nodes_[stack[--sp]];
    if (node.count > 0U) {
      for (std::uint32_t i = 0U; i < node.count; ++i) {
        const auto& tri = triangles_[primIndices_[node.left + i]];
        double t = 0.0;
        double u = 0.0;
        double v = 0.0;
        // Permit exact t == best.t so lower primitiveId wins deterministically without widening tMax.
        const double queryMax =
            best.hit() ? std::min(tMax, std::nextafter(best.t, std::numeric_limits<double>::infinity())) : bestTMax;
        if (intersectTriangleWatertight(ray, tri, tMin, queryMax, t, u, v)) {
          if (isBetterHit(t, tri.primitiveId, best)) {
            best = makeHit(tri, dir, t, u, v);
            bestTMax = best.t;
          }
        }
      }
      continue;
    }

    const double boxQueryMax = best.hit() ? std::min(tMax, best.t) : bestTMax;
    double nearL = 0.0;
    double nearR = 0.0;
    const bool hitL = intersectAabb(nodes_[node.left].bounds, origin, dir, tMin, boxQueryMax, nearL);
    const bool hitR = intersectAabb(nodes_[node.right].bounds, origin, dir, tMin, boxQueryMax, nearR);
    if (hitL && hitR) {
      // Visit closer child first by pushing farther child first.
      if (nearL <= nearR) {
        if (sp + 2U <= stack.size()) {
          stack[sp++] = node.right;
          stack[sp++] = node.left;
        }
      } else {
        if (sp + 2U <= stack.size()) {
          stack[sp++] = node.left;
          stack[sp++] = node.right;
        }
      }
    } else if (hitL) {
      if (sp + 1U <= stack.size()) stack[sp++] = node.left;
    } else if (hitR) {
      if (sp + 1U <= stack.size()) stack[sp++] = node.right;
    }
  }
  return best;
}

bool TriangleBvh::occluded(Vec3d origin, Vec3d dir, double tMin, double tMax) const noexcept {
  if (nodes_.empty() || !(tMax > tMin)) return false;
  const WatertightRay ray = makeWatertightRay(origin, dir);
  if (!ray.valid) return false;

  double rootNear = 0.0;
  if (!intersectAabb(nodes_[0].bounds, origin, dir, tMin, tMax, rootNear)) return false;

  std::array<std::uint32_t, 128> stack{};
  std::size_t sp = 0U;
  stack[sp++] = 0U;

  while (sp > 0U) {
    const Node& node = nodes_[stack[--sp]];
    if (node.count > 0U) {
      for (std::uint32_t i = 0U; i < node.count; ++i) {
        const auto& tri = triangles_[primIndices_[node.left + i]];
        double t = 0.0;
        double u = 0.0;
        double v = 0.0;
        if (intersectTriangleWatertight(ray, tri, tMin, tMax, t, u, v)) return true;
      }
      continue;
    }
    double nearL = 0.0;
    double nearR = 0.0;
    if (intersectAabb(nodes_[node.left].bounds, origin, dir, tMin, tMax, nearL) && sp < stack.size()) {
      stack[sp++] = node.left;
    }
    if (intersectAabb(nodes_[node.right].bounds, origin, dir, tMin, tMax, nearR) && sp < stack.size()) {
      stack[sp++] = node.right;
    }
  }
  return false;
}

TriangleHit TriangleBvh::closestHitBruteForce(Vec3d origin, Vec3d dir, double tMin, double tMax) const noexcept {
  TriangleHit best{};
  if (triangles_.empty() || !(tMax > tMin)) return best;
  const WatertightRay ray = makeWatertightRay(origin, dir);
  if (!ray.valid) return best;

  for (const auto& tri : triangles_) {
    double t = 0.0;
    double u = 0.0;
    double v = 0.0;
    if (intersectTriangleWatertight(ray, tri, tMin, tMax, t, u, v)) {
      if (isBetterHit(t, tri.primitiveId, best)) {
        best = makeHit(tri, dir, t, u, v);
      }
    }
  }
  return best;
}

bool TriangleBvh::occludedBruteForce(Vec3d origin, Vec3d dir, double tMin, double tMax) const noexcept {
  if (triangles_.empty() || !(tMax > tMin)) return false;
  const WatertightRay ray = makeWatertightRay(origin, dir);
  if (!ray.valid) return false;

  for (const auto& tri : triangles_) {
    double t = 0.0;
    double u = 0.0;
    double v = 0.0;
    if (intersectTriangleWatertight(ray, tri, tMin, tMax, t, u, v)) return true;
  }
  return false;
}

}  // namespace atlantis::gi_reference

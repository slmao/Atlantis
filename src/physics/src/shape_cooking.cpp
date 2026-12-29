#include "shape_cooking.h"

#include "jolt_runtime.h"

#include <atlantis/physics/physics_world.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <map>
#include <tuple>
#include <utility>
#include <vector>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Core/StreamIn.h>
#include <Jolt/Core/StreamOut.h>
#include <Jolt/Core/StreamUtils.h>
#include <Jolt/Core/UnorderedMap.h>
#include <Jolt/Physics/Collision/Shape/BoxShape.h>
#include <Jolt/Physics/Collision/Shape/CapsuleShape.h>
#include <Jolt/Physics/Collision/Shape/CompoundShape.h>
#include <Jolt/Physics/Collision/Shape/ConvexHullShape.h>
#include <Jolt/Physics/Collision/Shape/HeightFieldShape.h>
#include <Jolt/Physics/Collision/Shape/MeshShape.h>
#include <Jolt/Physics/Collision/Shape/RotatedTranslatedShape.h>
#include <Jolt/Physics/Collision/Shape/ScaledShape.h>
#include <Jolt/Physics/Collision/Shape/SphereShape.h>
#include <Jolt/Physics/Collision/Shape/StaticCompoundShape.h>
#endif

namespace atlantis::physics {

namespace {

constexpr std::array<std::uint8_t, 8> kMagic = {'A', 'P', 'H', 'Y', 'S', '1', '\0', '\0'};

[[nodiscard]] bool isFinite3(const std::array<float, 3>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

[[nodiscard]] bool isFinite4(const std::array<float, 4>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]) && std::isfinite(v[3]);
}

[[nodiscard]] bool tryNormalizeQuat(const std::array<float, 4>& q, std::array<float, 4>& out) noexcept {
  if (!isFinite4(q)) return false;
  const double lenSq = static_cast<double>(q[0]) * q[0] + static_cast<double>(q[1]) * q[1] +
                       static_cast<double>(q[2]) * q[2] + static_cast<double>(q[3]) * q[3];
  if (!(lenSq > 1e-12)) return false;
  const double invLen = 1.0 / std::sqrt(lenSq);
  out = {static_cast<float>(q[0] * invLen), static_cast<float>(q[1] * invLen),
         static_cast<float>(q[2] * invLen), static_cast<float>(q[3] * invLen)};
  return true;
}

[[nodiscard]] bool isNearZero3(const std::array<float, 3>& v) noexcept {
  return std::fabs(v[0]) <= 1e-6f && std::fabs(v[1]) <= 1e-6f && std::fabs(v[2]) <= 1e-6f;
}

[[nodiscard]] bool isNearUnitScale(const std::array<float, 3>& s) noexcept {
  constexpr float kEps = 1e-4f;
  return std::fabs(s[0] - 1.0f) <= kEps && std::fabs(s[1] - 1.0f) <= kEps && std::fabs(s[2] - 1.0f) <= kEps;
}

[[nodiscard]] std::uint64_t fnv1a64(std::span<const std::uint8_t> data) noexcept {
  std::uint64_t h = 14695981039346656037ULL;
  for (std::uint8_t b : data) {
    h ^= static_cast<std::uint64_t>(b);
    h *= 1099511628211ULL;
  }
  return h;
}

void writeU32Le(std::uint8_t* dst, std::uint32_t v) noexcept {
  dst[0] = static_cast<std::uint8_t>(v & 0xFFu);
  dst[1] = static_cast<std::uint8_t>((v >> 8u) & 0xFFu);
  dst[2] = static_cast<std::uint8_t>((v >> 16u) & 0xFFu);
  dst[3] = static_cast<std::uint8_t>((v >> 24u) & 0xFFu);
}

void writeU64Le(std::uint8_t* dst, std::uint64_t v) noexcept {
  for (int i = 0; i < 8; ++i) dst[i] = static_cast<std::uint8_t>((v >> (i * 8)) & 0xFFu);
}

[[nodiscard]] std::uint32_t readU32Le(const std::uint8_t* src) noexcept {
  return static_cast<std::uint32_t>(src[0]) | (static_cast<std::uint32_t>(src[1]) << 8u) |
         (static_cast<std::uint32_t>(src[2]) << 16u) | (static_cast<std::uint32_t>(src[3]) << 24u);
}

[[nodiscard]] std::uint64_t readU64Le(const std::uint8_t* src) noexcept {
  std::uint64_t v = 0u;
  for (int i = 0; i < 8; ++i) v |= static_cast<std::uint64_t>(src[i]) << (i * 8);
  return v;
}

[[nodiscard]] bool isValidShapeKindValue(std::uint32_t raw) noexcept {
  return raw >= static_cast<std::uint32_t>(ShapeKind::Box) &&
         raw <= static_cast<std::uint32_t>(ShapeKind::Compound);
}

#if ATLANTIS_PHYSICS_HAS_JOLT

class MemoryStreamOut final : public JPH::StreamOut {
 public:
  void WriteBytes(const void* inData, size_t inNumBytes) override {
    if (inNumBytes == 0u) return;
    const auto* bytes = static_cast<const std::uint8_t*>(inData);
    buffer_.insert(buffer_.end(), bytes, bytes + inNumBytes);
  }

  bool IsFailed() const override { return failed_; }

  const std::vector<std::uint8_t>& bytes() const noexcept { return buffer_; }

 private:
  std::vector<std::uint8_t> buffer_;
  bool failed_ = false;
};

class MemoryStreamIn final : public JPH::StreamIn {
 public:
  explicit MemoryStreamIn(std::span<const std::uint8_t> data) noexcept : data_(data) {}

  void ReadBytes(void* outData, size_t inNumBytes) override {
    if (inNumBytes == 0u) return;
    if (pos_ + inNumBytes > data_.size()) {
      eof_ = true;
      failed_ = true;
      return;
    }
    std::memcpy(outData, data_.data() + pos_, inNumBytes);
    pos_ += inNumBytes;
  }

  bool IsEOF() const override { return eof_; }
  bool IsFailed() const override { return failed_; }
  bool allConsumed() const noexcept { return !failed_ && pos_ == data_.size(); }

 private:
  std::span<const std::uint8_t> data_;
  std::size_t pos_ = 0u;
  bool eof_ = false;
  bool failed_ = false;
};

[[nodiscard]] bool triangleIsNonDegenerate(const JPH::Float3& a, const JPH::Float3& b, const JPH::Float3& c) noexcept {
  const float abx = b.x - a.x, aby = b.y - a.y, abz = b.z - a.z;
  const float acx = c.x - a.x, acy = c.y - a.y, acz = c.z - a.z;
  const float cx = aby * acz - abz * acy;
  const float cy = abz * acx - abx * acz;
  const float cz = abx * acy - aby * acx;
  const float areaSq = cx * cx + cy * cy + cz * cz;
  return std::isfinite(areaSq) && areaSq > 1e-12f;
}

// Deterministic spatial vertex-grid clustering for StaticTriangleMesh simplification (Spec 0350 R1).
void simplifyTriangleMesh(const std::vector<JPH::Float3>& inVerts,
                          const std::vector<JPH::IndexedTriangle>& inTris,
                          float targetRatio,
                          std::vector<JPH::Float3>& outVerts,
                          std::vector<JPH::IndexedTriangle>& outTris) {
  if (targetRatio >= 0.999f || inVerts.size() <= 4u || inTris.size() <= 4u) {
    outVerts = inVerts;
    outTris = inTris;
    return;
  }

  float minX = inVerts[0].x, maxX = inVerts[0].x;
  float minY = inVerts[0].y, maxY = inVerts[0].y;
  float minZ = inVerts[0].z, maxZ = inVerts[0].z;
  for (const JPH::Float3& v : inVerts) {
    minX = std::min(minX, v.x);
    maxX = std::max(maxX, v.x);
    minY = std::min(minY, v.y);
    maxY = std::max(maxY, v.y);
    minZ = std::min(minZ, v.z);
    maxZ = std::max(maxZ, v.z);
  }
  const float extX = std::max(maxX - minX, 1e-5f);
  const float extY = std::max(maxY - minY, 1e-5f);
  const float extZ = std::max(maxZ - minZ, 1e-5f);

  const double targetVerts = std::max(4.0, static_cast<double>(inVerts.size()) * static_cast<double>(targetRatio));
  const std::uint32_t baseGrid = std::max<std::uint32_t>(2u, static_cast<std::uint32_t>(std::cbrt(targetVerts) + 0.5));

  // Retry with progressively finer grids if an aggressive ratio collapses every triangle.
  for (int attempt = 0; attempt < 4; ++attempt) {
    const std::uint32_t grid = baseGrid << static_cast<unsigned>(attempt);
    struct CellAcc {
      double sx = 0.0, sy = 0.0, sz = 0.0;
      std::uint32_t count = 0u;
      std::uint32_t outIndex = 0u;
    };
    using CellKey = std::tuple<std::uint32_t, std::uint32_t, std::uint32_t>;
    std::map<CellKey, CellAcc> cells;
    std::vector<CellKey> vertToCell(inVerts.size());

    for (std::size_t i = 0; i < inVerts.size(); ++i) {
      const JPH::Float3& v = inVerts[i];
      const auto quant = [grid](float val, float lo, float ext) -> std::uint32_t {
        const float t = std::clamp((val - lo) / ext, 0.0f, 1.0f);
        return std::min<std::uint32_t>(grid - 1u, static_cast<std::uint32_t>(t * static_cast<float>(grid)));
      };
      const CellKey key{quant(v.x, minX, extX), quant(v.y, minY, extY), quant(v.z, minZ, extZ)};
      vertToCell[i] = key;
      CellAcc& acc = cells[key];
      acc.sx += static_cast<double>(v.x);
      acc.sy += static_cast<double>(v.y);
      acc.sz += static_cast<double>(v.z);
      ++acc.count;
    }

    outVerts.clear();
    outVerts.reserve(cells.size());
    for (auto& [key, acc] : cells) {
      acc.outIndex = static_cast<std::uint32_t>(outVerts.size());
      const double inv = 1.0 / static_cast<double>(acc.count);
      outVerts.emplace_back(static_cast<float>(acc.sx * inv), static_cast<float>(acc.sy * inv),
                            static_cast<float>(acc.sz * inv));
    }

    outTris.clear();
    outTris.reserve(inTris.size());
    for (const JPH::IndexedTriangle& tri : inTris) {
      const std::uint32_t i0 = cells[vertToCell[tri.mIdx[0]]].outIndex;
      const std::uint32_t i1 = cells[vertToCell[tri.mIdx[1]]].outIndex;
      const std::uint32_t i2 = cells[vertToCell[tri.mIdx[2]]].outIndex;
      if (i0 == i1 || i1 == i2 || i2 == i0) continue;
      if (!triangleIsNonDegenerate(outVerts[i0], outVerts[i1], outVerts[i2])) continue;
      outTris.emplace_back(i0, i1, i2);
    }
    if (!outTris.empty()) return;
  }

  outVerts = inVerts;
  outTris = inTris;
}

[[nodiscard]] Result<JPH::ShapeRefC, PhysicsError> buildPrimitiveShape(ShapeKind kind,
                                                                       const std::array<float, 3>& params) {
  using R = Result<JPH::ShapeRefC, PhysicsError>;
  switch (kind) {
    case ShapeKind::Box: {
      if (!isFinite3(params) || !(params[0] > 0.0f) || !(params[1] > 0.0f) || !(params[2] > 0.0f)) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Box halfExtents must be finite and > 0."});
      }
      const float minHalf = std::min({params[0], params[1], params[2]});
      const float convexRadius = std::min(JPH::cDefaultConvexRadius, minHalf * 0.5f);
      JPH::BoxShapeSettings s(JPH::Vec3(params[0], params[1], params[2]), convexRadius);
      s.SetEmbedded();
      const auto res = s.Create();
      if (res.HasError()) return R::Err(PhysicsError{PhysicsErrorCode::SimulationError, res.GetError().c_str()});
      return R::Ok(res.Get());
    }
    case ShapeKind::Sphere: {
      if (!std::isfinite(params[0]) || !(params[0] > 0.0f)) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Sphere radius must be finite and > 0."});
      }
      JPH::SphereShapeSettings s(params[0]);
      s.SetEmbedded();
      const auto res = s.Create();
      if (res.HasError()) return R::Err(PhysicsError{PhysicsErrorCode::SimulationError, res.GetError().c_str()});
      return R::Ok(res.Get());
    }
    case ShapeKind::Capsule: {
      if (!std::isfinite(params[0]) || !(params[0] > 0.0f) || !std::isfinite(params[1]) || !(params[1] > 0.0f)) {
        return R::Err(
            PhysicsError{PhysicsErrorCode::InvalidArgument, "Capsule radius and halfHeight must be finite and > 0."});
      }
      JPH::CapsuleShapeSettings s(params[1], params[0]);
      s.SetEmbedded();
      const auto res = s.Create();
      if (res.HasError()) return R::Err(PhysicsError{PhysicsErrorCode::SimulationError, res.GetError().c_str()});
      return R::Ok(res.Get());
    }
    default:
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Unsupported primitive ShapeKind."});
  }
}

void pushSeg(std::vector<DebugLineSegment>& out,
             std::uint32_t maxTotal,
             const JPH::RVec3& a,
             const JPH::RVec3& b,
             const std::array<float, 4>& color) {
  if (out.size() >= maxTotal) return;
  const std::array<float, 3> pa{static_cast<float>(a.GetX()), static_cast<float>(a.GetY()),
                                static_cast<float>(a.GetZ())};
  const std::array<float, 3> pb{static_cast<float>(b.GetX()), static_cast<float>(b.GetY()),
                                static_cast<float>(b.GetZ())};
  if (!isFinite3(pa) || !isFinite3(pb)) return;
  out.push_back(DebugLineSegment{pa, pb, color});
}

void appendBoxLines(const JPH::Vec3& halfExtents,
                    const JPH::RMat44& xform,
                    const std::array<float, 4>& color,
                    std::uint32_t maxTotal,
                    std::vector<DebugLineSegment>& out) {
  const float hx = std::fabs(halfExtents.GetX());
  const float hy = std::fabs(halfExtents.GetY());
  const float hz = std::fabs(halfExtents.GetZ());
  const std::array<JPH::RVec3, 8> c = {
      xform * JPH::Vec3(-hx, -hy, -hz), xform * JPH::Vec3(+hx, -hy, -hz),
      xform * JPH::Vec3(+hx, +hy, -hz), xform * JPH::Vec3(-hx, +hy, -hz),
      xform * JPH::Vec3(-hx, -hy, +hz), xform * JPH::Vec3(+hx, -hy, +hz),
      xform * JPH::Vec3(+hx, +hy, +hz), xform * JPH::Vec3(-hx, +hy, +hz),
  };
  constexpr std::array<std::pair<int, int>, 12> kEdges = {
      {{0, 1}, {1, 2}, {2, 3}, {3, 0}, {4, 5}, {5, 6}, {6, 7}, {7, 4}, {0, 4}, {1, 5}, {2, 6}, {3, 7}}};
  for (auto [i0, i1] : kEdges) pushSeg(out, maxTotal, c[i0], c[i1], color);
}

void appendCircleLines(const JPH::RMat44& xform,
                       const JPH::Vec3& center,
                       const JPH::Vec3& axisU,
                       const JPH::Vec3& axisV,
                       float radius,
                       int steps,
                       const std::array<float, 4>& color,
                       std::uint32_t maxTotal,
                       std::vector<DebugLineSegment>& out) {
  constexpr float kTwoPi = 6.28318530717958647692f;
  JPH::RVec3 prev = xform * (center + axisU * radius);
  for (int i = 1; i <= steps; ++i) {
    const float a = (kTwoPi * static_cast<float>(i)) / static_cast<float>(steps);
    const JPH::RVec3 cur = xform * (center + axisU * (std::cos(a) * radius) + axisV * (std::sin(a) * radius));
    pushSeg(out, maxTotal, prev, cur, color);
    prev = cur;
  }
}

void appendArcLines(const JPH::RMat44& xform,
                    const JPH::Vec3& center,
                    const JPH::Vec3& axisU,
                    const JPH::Vec3& axisV,
                    float radius,
                    float startAngle,
                    float endAngle,
                    int steps,
                    const std::array<float, 4>& color,
                    std::uint32_t maxTotal,
                    std::vector<DebugLineSegment>& out) {
  JPH::RVec3 prev = xform * (center + axisU * (std::cos(startAngle) * radius) + axisV * (std::sin(startAngle) * radius));
  for (int i = 1; i <= steps; ++i) {
    const float t = static_cast<float>(i) / static_cast<float>(steps);
    const float a = startAngle + (endAngle - startAngle) * t;
    const JPH::RVec3 cur = xform * (center + axisU * (std::cos(a) * radius) + axisV * (std::sin(a) * radius));
    pushSeg(out, maxTotal, prev, cur, color);
    prev = cur;
  }
}

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace

std::uint64_t physicsShapeCacheFingerprint() noexcept {
  // Changes whenever pinned Jolt commit, precision, determinism flag, or object-layer schema changes (ADR 0384 D2).
  constexpr char kTag[] = "jolt=cf16769bb0ed|double_precision=0|deterministic=1|layer_schema=2|envelope=1";
  const auto* ptr = reinterpret_cast<const std::uint8_t*>(kTag);
  return fnv1a64(std::span<const std::uint8_t>(ptr, sizeof(kTag) - 1u));
}

bool detail::isValidPositiveScaleForShape(ShapeKind kind, const std::array<float, 3>& scale) noexcept {
  if (!isFinite3(scale)) return false;
  constexpr float kMinScale = 1e-4f;
  if (!(scale[0] >= kMinScale) || !(scale[1] >= kMinScale) || !(scale[2] >= kMinScale)) return false;
  if (kind == ShapeKind::Sphere || kind == ShapeKind::Capsule) {
    const float maxS = std::max({scale[0], scale[1], scale[2]});
    const float tol = 1e-4f * maxS;
    return std::fabs(scale[0] - scale[1]) <= tol && std::fabs(scale[0] - scale[2]) <= tol;
  }
  return true;
}

Result<ShapeBlobInfo, PhysicsError> inspectShapeBlob(std::span<const std::uint8_t> blob) {
  using R = Result<ShapeBlobInfo, PhysicsError>;
  if (blob.size() < detail::kShapeBlobHeaderBytes) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Shape blob is smaller than .aphysshape header."});
  }
  if (std::memcmp(blob.data(), kMagic.data(), kMagic.size()) != 0) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Shape blob has invalid .aphysshape magic."});
  }
  const std::uint32_t schemaVersion = readU32Le(blob.data() + 8u);
  if (schemaVersion != detail::kShapeBlobSchemaVersion) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "Unsupported .aphysshape schema version (re-cook required)."});
  }
  const std::uint32_t flags = readU32Le(blob.data() + 12u);
  const std::uint64_t fingerprint = readU64Le(blob.data() + 16u);
  if (fingerprint != physicsShapeCacheFingerprint()) {
    return R::Err(
        PhysicsError{PhysicsErrorCode::Refused, "Stale .aphysshape Jolt/layer/precision fingerprint (re-cook required)."});
  }
  const std::uint32_t rawKind = readU32Le(blob.data() + 24u);
  if (!isValidShapeKindValue(rawKind)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Shape blob has invalid ShapeKind."});
  }
  const std::uint32_t payloadBytes = readU32Le(blob.data() + 28u);
  const std::uint64_t expectedHash = readU64Le(blob.data() + 32u);
  if (payloadBytes == 0u || detail::kShapeBlobHeaderBytes + static_cast<std::size_t>(payloadBytes) != blob.size()) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Shape blob payload length mismatch or truncated."});
  }
  const std::uint64_t actualHash = fnv1a64(blob.subspan(detail::kShapeBlobHeaderBytes, payloadBytes));
  if (actualHash != expectedHash) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Shape blob payload integrity checksum mismatch."});
  }

  ShapeBlobInfo info{};
  info.schemaVersion = schemaVersion;
  info.joltFingerprint = fingerprint;
  info.shapeKind = static_cast<ShapeKind>(rawKind);
  info.payloadBytes = payloadBytes;
  info.isDynamicCompatible = (flags & detail::kShapeBlobFlagDynamicCompatible) != 0u;
  std::memcpy(info.sourceContentSha256.data(), blob.data() + 40u, 32u);
  std::memcpy(info.configSha256.data(), blob.data() + 72u, 32u);
  return R::Ok(info);
}

Result<std::vector<std::uint8_t>, PhysicsError> cookShapeToBlob(const ShapeCookDesc& desc) {
  using R = Result<std::vector<std::uint8_t>, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)desc;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  auto lease = detail::acquireJoltRuntimeLease();
  JPH::ShapeRefC builtShape;
  bool dynamicCompatible = false;

  switch (desc.kind) {
    case ShapeKind::ConvexHull: {
      if (desc.verticesXyz.size() < 12u || (desc.verticesXyz.size() % 3u) != 0u) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "ConvexHull requires at least 4 finite vertices (12 floats)."});
      }
      if (!std::isfinite(desc.convexHullMaxError) || desc.convexHullMaxError < 0.0f) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "convexHullMaxError must be finite and >= 0."});
      }
      const std::size_t vertCount = desc.verticesXyz.size() / 3u;
      JPH::Array<JPH::Vec3> pts;
      pts.reserve(vertCount);
      for (std::size_t i = 0; i < vertCount; ++i) {
        const float x = desc.verticesXyz[i * 3u + 0u];
        const float y = desc.verticesXyz[i * 3u + 1u];
        const float z = desc.verticesXyz[i * 3u + 2u];
        if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z)) {
          return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "ConvexHull vertex contains non-finite value."});
        }
        pts.emplace_back(x, y, z);
      }
      JPH::ConvexHullShapeSettings settings(pts, desc.convexHullMaxError);
      settings.SetEmbedded();
      const auto res = settings.Create();
      if (res.HasError()) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   std::string("Jolt ConvexHullShape creation failed: ") + res.GetError().c_str()});
      }
      builtShape = res.Get();
      dynamicCompatible = true;
      break;
    }

    case ShapeKind::TriangleMesh: {
      if (desc.verticesXyz.size() < 9u || (desc.verticesXyz.size() % 3u) != 0u) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "TriangleMesh requires at least 3 finite vertices (9 floats)."});
      }
      if (desc.indices.size() < 3u || (desc.indices.size() % 3u) != 0u) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "TriangleMesh requires non-empty triangle indices (multiple of 3)."});
      }
      if (!std::isfinite(desc.simplifyTargetRatio) || !(desc.simplifyTargetRatio > 0.0f) ||
          desc.simplifyTargetRatio > 1.0f) {
        return R::Err(
            PhysicsError{PhysicsErrorCode::InvalidArgument, "simplifyTargetRatio must be finite and in (0, 1]."});
      }
      const std::size_t vertCount = desc.verticesXyz.size() / 3u;
      std::vector<JPH::Float3> rawVerts;
      rawVerts.reserve(vertCount);
      for (std::size_t i = 0; i < vertCount; ++i) {
        const float x = desc.verticesXyz[i * 3u + 0u];
        const float y = desc.verticesXyz[i * 3u + 1u];
        const float z = desc.verticesXyz[i * 3u + 2u];
        if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z)) {
          return R::Err(
              PhysicsError{PhysicsErrorCode::InvalidArgument, "TriangleMesh vertex contains non-finite value."});
        }
        rawVerts.emplace_back(x, y, z);
      }
      std::vector<JPH::IndexedTriangle> rawTris;
      rawTris.reserve(desc.indices.size() / 3u);
      for (std::size_t i = 0; i < desc.indices.size(); i += 3u) {
        const std::uint32_t i0 = desc.indices[i + 0u];
        const std::uint32_t i1 = desc.indices[i + 1u];
        const std::uint32_t i2 = desc.indices[i + 2u];
        if (i0 >= vertCount || i1 >= vertCount || i2 >= vertCount) {
          return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "TriangleMesh index out of vertex bounds."});
        }
        if (i0 == i1 || i1 == i2 || i2 == i0) continue;
        if (!triangleIsNonDegenerate(rawVerts[i0], rawVerts[i1], rawVerts[i2])) continue;
        rawTris.emplace_back(i0, i1, i2);
      }
      if (rawTris.empty()) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "TriangleMesh contains no non-degenerate triangles."});
      }

      std::vector<JPH::Float3> finalVerts;
      std::vector<JPH::IndexedTriangle> finalTris;
      simplifyTriangleMesh(rawVerts, rawTris, desc.simplifyTargetRatio, finalVerts, finalTris);

      JPH::VertexList jVerts;
      jVerts.reserve(finalVerts.size());
      for (const JPH::Float3& v : finalVerts) jVerts.push_back(v);
      JPH::IndexedTriangleList jTris;
      jTris.reserve(finalTris.size());
      for (const JPH::IndexedTriangle& t : finalTris) jTris.push_back(t);
      JPH::MeshShapeSettings settings(std::move(jVerts), std::move(jTris));
      settings.SetEmbedded();
      const auto res = settings.Create();
      if (res.HasError()) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   std::string("Jolt MeshShape creation failed: ") + res.GetError().c_str()});
      }
      builtShape = res.Get();
      dynamicCompatible = false;
      break;
    }

    case ShapeKind::HeightField: {
      if (desc.heightBlockSize < 2u || desc.heightBlockSize > 8u) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "HeightField blockSize must be in [2, 8]."});
      }
      if (desc.heightSampleCount < desc.heightBlockSize * 2u || (desc.heightSampleCount % desc.heightBlockSize) != 0u) {
        return R::Err(PhysicsError{
            PhysicsErrorCode::InvalidArgument,
            "HeightField sampleCount must be >= 2 * blockSize and divisible by blockSize."});
      }
      const std::size_t expectedSamples =
          static_cast<std::size_t>(desc.heightSampleCount) * static_cast<std::size_t>(desc.heightSampleCount);
      if (desc.heightSamples.size() != expectedSamples) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "HeightField sample count mismatch (expected sampleCount * sampleCount)."});
      }
      if (!isFinite3(desc.heightOffset) || !isFinite3(desc.heightScale) || !(desc.heightScale[0] > 0.0f) ||
          !(desc.heightScale[1] > 0.0f) || !(desc.heightScale[2] > 0.0f)) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "HeightField offset must be finite and scale must be finite and > 0."});
      }
      for (float h : desc.heightSamples) {
        if (!std::isfinite(h)) {
          return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "HeightField sample contains NaN/Inf."});
        }
      }
      JPH::HeightFieldShapeSettings settings(
          desc.heightSamples.data(),
          JPH::Vec3(desc.heightOffset[0], desc.heightOffset[1], desc.heightOffset[2]),
          JPH::Vec3(desc.heightScale[0], desc.heightScale[1], desc.heightScale[2]),
          desc.heightSampleCount);
      settings.mBlockSize = desc.heightBlockSize;
      settings.SetEmbedded();
      const auto res = settings.Create();
      if (res.HasError()) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   std::string("Jolt HeightFieldShape creation failed: ") + res.GetError().c_str()});
      }
      builtShape = res.Get();
      dynamicCompatible = false;
      break;
    }

    case ShapeKind::Compound: {
      if (desc.compoundChildren.empty()) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Compound shape requires at least one child."});
      }
      JPH::StaticCompoundShapeSettings compoundSettings;
      compoundSettings.SetEmbedded();
      bool allChildrenDynamicCompatible = true;
      for (std::size_t i = 0; i < desc.compoundChildren.size(); ++i) {
        const SubShapeCookDesc& child = desc.compoundChildren[i];
        if (!isFinite3(child.localPosition)) {
          return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Compound child localPosition must be finite."});
        }
        std::array<float, 4> q{};
        if (!tryNormalizeQuat(child.localRotation, q)) {
          return R::Err(
              PhysicsError{PhysicsErrorCode::InvalidArgument, "Compound child localRotation quaternion is invalid."});
        }
        if (!detail::isValidPositiveScaleForShape(child.kind, child.localScale)) {
          return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                     "Compound child localScale is invalid or non-uniform for shape kind."});
        }
        JPH::ShapeRefC childBase;
        if (child.kind == ShapeKind::Box || child.kind == ShapeKind::Sphere || child.kind == ShapeKind::Capsule) {
          auto prim = buildPrimitiveShape(child.kind, child.shapeParams);
          if (prim.isErr()) return R::Err(prim.error());
          childBase = prim.value();
        } else {
          if (child.cookedBlob.empty()) {
            return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                       "Complex compound child requires a cooked .aphysshape blob."});
          }
          ShapeBlobInfo childInfo{};
          auto restored = detail::restoreJoltShapeFromBlob(child.cookedBlob, &childInfo);
          if (restored.isErr()) return R::Err(restored.error());
          if (childInfo.shapeKind != child.kind) {
            return R::Err(
                PhysicsError{PhysicsErrorCode::InvalidArgument, "Compound child blob ShapeKind does not match desc."});
          }
          if (!childInfo.isDynamicCompatible) allChildrenDynamicCompatible = false;
          childBase = restored.value();
        }

        auto wrapped = detail::wrapShapeWithScaleAndLocalCenter(childBase.GetPtr(), child.kind, {0.0f, 0.0f, 0.0f},
                                                                child.localScale);
        if (wrapped.isErr()) return R::Err(wrapped.error());
        compoundSettings.AddShape(
            JPH::Vec3(child.localPosition[0], child.localPosition[1], child.localPosition[2]),
            JPH::Quat(q[0], q[1], q[2], q[3]), wrapped.value().GetPtr(), child.subColliderId);
      }
      const auto res = compoundSettings.Create();
      if (res.HasError()) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   std::string("Jolt StaticCompoundShape creation failed: ") + res.GetError().c_str()});
      }
      builtShape = res.Get();
      dynamicCompatible = allChildrenDynamicCompatible;
      break;
    }

    default:
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "cookShapeToBlob supports ConvexHull, TriangleMesh, HeightField, or Compound."});
  }

  MemoryStreamOut streamOut;
  JPH::Shape::ShapeToIDMap shapeMap;
  JPH::Shape::MaterialToIDMap materialMap;
  builtShape->SaveWithChildren(streamOut, shapeMap, materialMap);
  if (streamOut.IsFailed() || streamOut.bytes().empty()) {
    return R::Err(PhysicsError{PhysicsErrorCode::SimulationError, "Jolt Shape::SaveWithChildren failed."});
  }

  const std::vector<std::uint8_t>& payload = streamOut.bytes();
  if (payload.size() > std::numeric_limits<std::uint32_t>::max()) {
    return R::Err(PhysicsError{PhysicsErrorCode::CapacityExceeded, "Cooked Jolt shape exceeds 4 GiB limit."});
  }
  const std::uint64_t payloadHash = fnv1a64(payload);

  std::vector<std::uint8_t> out(detail::kShapeBlobHeaderBytes + payload.size());
  std::memcpy(out.data(), kMagic.data(), kMagic.size());
  writeU32Le(out.data() + 8u, detail::kShapeBlobSchemaVersion);
  writeU32Le(out.data() + 12u, dynamicCompatible ? detail::kShapeBlobFlagDynamicCompatible : 0u);
  writeU64Le(out.data() + 16u, physicsShapeCacheFingerprint());
  writeU32Le(out.data() + 24u, static_cast<std::uint32_t>(desc.kind));
  writeU32Le(out.data() + 28u, static_cast<std::uint32_t>(payload.size()));
  writeU64Le(out.data() + 32u, payloadHash);
  std::memcpy(out.data() + 40u, desc.sourceContentSha256.data(), 32u);
  std::memcpy(out.data() + 72u, desc.configSha256.data(), 32u);
  std::memcpy(out.data() + detail::kShapeBlobHeaderBytes, payload.data(), payload.size());
  return R::Ok(std::move(out));
#endif
}

#if ATLANTIS_PHYSICS_HAS_JOLT

Result<JPH::ShapeRefC, PhysicsError> detail::restoreJoltShapeFromBlob(std::span<const std::uint8_t> blob,
                                                                      ShapeBlobInfo* outInfo) {
  using R = Result<JPH::ShapeRefC, PhysicsError>;
  auto infoRes = inspectShapeBlob(blob);
  if (infoRes.isErr()) return R::Err(infoRes.error());
  const ShapeBlobInfo& info = infoRes.value();

  MemoryStreamIn streamIn(blob.subspan(kShapeBlobHeaderBytes, info.payloadBytes));
  JPH::Shape::IDToShapeMap shapeMap;
  JPH::Shape::IDToMaterialMap materialMap;
  const JPH::Shape::ShapeResult restored = JPH::Shape::sRestoreWithChildren(streamIn, shapeMap, materialMap);
  if (restored.HasError() || !streamIn.allConsumed() || restored.Get() == nullptr) {
    return R::Err(PhysicsError{
        PhysicsErrorCode::InvalidArgument,
        restored.HasError() ? (std::string("Jolt sRestoreWithChildren failed: ") + restored.GetError().c_str())
                            : "Jolt sRestoreWithChildren failed: trailing or incomplete payload."});
  }
  if (outInfo != nullptr) *outInfo = info;
  return R::Ok(restored.Get());
}

Result<JPH::ShapeRefC, PhysicsError> detail::wrapShapeWithScaleAndLocalCenter(
    const JPH::Shape* baseShape,
    ShapeKind kind,
    const std::array<float, 3>& localCenter,
    const std::array<float, 3>& scale) {
  using R = Result<JPH::ShapeRefC, PhysicsError>;
  if (baseShape == nullptr) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Base Jolt shape is null."});
  }
  if (!isFinite3(localCenter)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "localCenter must be finite."});
  }
  if (!isValidPositiveScaleForShape(kind, scale)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Shape scale must be finite, positive, and uniform for Sphere/Capsule."});
  }

  JPH::ShapeRefC current(baseShape);
  if (!isNearUnitScale(scale)) {
    const JPH::Vec3 jScale(scale[0], scale[1], scale[2]);
    if (!current->IsValidScale(jScale)) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Jolt Shape::IsValidScale rejected the requested scale for this shape."});
    }
    JPH::ScaledShapeSettings scaledSettings(current.GetPtr(), jScale);
    scaledSettings.SetEmbedded();
    const auto res = scaledSettings.Create();
    if (res.HasError()) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 std::string("Jolt ScaledShape creation failed: ") + res.GetError().c_str()});
    }
    current = res.Get();
  }

  if (!isNearZero3(localCenter)) {
    // Scale localCenter alongside the shape so LocalCenter is authored in entity-local units.
    const JPH::Vec3 offset(localCenter[0] * scale[0], localCenter[1] * scale[1], localCenter[2] * scale[2]);
    JPH::RotatedTranslatedShapeSettings rtSettings(offset, JPH::Quat::sIdentity(), current.GetPtr());
    rtSettings.SetEmbedded();
    const auto res = rtSettings.Create();
    if (res.HasError()) {
      return R::Err(PhysicsError{PhysicsErrorCode::SimulationError,
                                 std::string("Jolt RotatedTranslatedShape creation failed: ") + res.GetError().c_str()});
    }
    current = res.Get();
  }
  return R::Ok(current);
}

void detail::appendJoltShapeWireframe(const JPH::Shape* shape,
                                      const JPH::RMat44& comWorldTransform,
                                      const JPH::Vec3& scale,
                                      const std::array<float, 4>& color,
                                      std::uint32_t maxTotalSegments,
                                      std::vector<DebugLineSegment>& outSegments) {
  if (shape == nullptr || outSegments.size() >= maxTotalSegments) return;

  switch (shape->GetSubType()) {
    case JPH::EShapeSubType::RotatedTranslated: {
      const auto* rt = static_cast<const JPH::RotatedTranslatedShape*>(shape);
      const JPH::Shape* inner = rt->GetInnerShape();
      // Recover shape-origin transform, apply child local RT, then re-enter inner COM space.
      const JPH::RMat44 originWorld = comWorldTransform * JPH::RMat44::sTranslation(-rt->GetCenterOfMass() * scale);
      const JPH::RMat44 childOrigin =
          originWorld * JPH::RMat44::sRotationTranslation(rt->GetRotation(), rt->GetPosition() * scale);
      const JPH::RMat44 childCom = childOrigin * JPH::RMat44::sTranslation(inner->GetCenterOfMass() * scale);
      appendJoltShapeWireframe(inner, childCom, scale, color, maxTotalSegments, outSegments);
      return;
    }

    case JPH::EShapeSubType::Scaled: {
      const auto* sc = static_cast<const JPH::ScaledShape*>(shape);
      const JPH::Shape* inner = sc->GetInnerShape();
      const JPH::Vec3 combinedScale = scale * sc->GetScale();
      appendJoltShapeWireframe(inner, comWorldTransform, combinedScale, color, maxTotalSegments, outSegments);
      return;
    }

    case JPH::EShapeSubType::StaticCompound:
    case JPH::EShapeSubType::MutableCompound: {
      const auto* comp = static_cast<const JPH::CompoundShape*>(shape);
      const JPH::RMat44 originWorld = comWorldTransform * JPH::RMat44::sTranslation(-comp->GetCenterOfMass() * scale);
      for (JPH::uint i = 0; i < comp->GetNumSubShapes() && outSegments.size() < maxTotalSegments; ++i) {
        const JPH::CompoundShape::SubShape& sub = comp->GetSubShape(i);
        const JPH::RMat44 subOrigin = originWorld * JPH::RMat44::sRotationTranslation(
                                                        sub.GetRotation(), sub.GetPositionCOM() * scale -
                                                                               sub.GetRotation() *
                                                                                   (sub.mShape->GetCenterOfMass() * scale));
        const JPH::RMat44 subCom = subOrigin * JPH::RMat44::sTranslation(sub.mShape->GetCenterOfMass() * scale);
        appendJoltShapeWireframe(sub.mShape.GetPtr(), subCom, scale, color, maxTotalSegments, outSegments);
      }
      return;
    }

    case JPH::EShapeSubType::Box: {
      const auto* box = static_cast<const JPH::BoxShape*>(shape);
      appendBoxLines(box->GetHalfExtent() * scale, comWorldTransform, color, maxTotalSegments, outSegments);
      return;
    }

    case JPH::EShapeSubType::Sphere: {
      const auto* sph = static_cast<const JPH::SphereShape*>(shape);
      const float r = sph->GetRadius() * std::fabs(scale.GetX());
      appendCircleLines(comWorldTransform, JPH::Vec3::sZero(), JPH::Vec3::sAxisX(), JPH::Vec3::sAxisY(), r, 16, color,
                        maxTotalSegments, outSegments);
      appendCircleLines(comWorldTransform, JPH::Vec3::sZero(), JPH::Vec3::sAxisX(), JPH::Vec3::sAxisZ(), r, 16, color,
                        maxTotalSegments, outSegments);
      appendCircleLines(comWorldTransform, JPH::Vec3::sZero(), JPH::Vec3::sAxisY(), JPH::Vec3::sAxisZ(), r, 16, color,
                        maxTotalSegments, outSegments);
      return;
    }

    case JPH::EShapeSubType::Capsule: {
      const auto* cap = static_cast<const JPH::CapsuleShape*>(shape);
      const float s = std::fabs(scale.GetX());
      const float r = cap->GetRadius() * s;
      const float hh = cap->GetHalfHeightOfCylinder() * s;
      const JPH::Vec3 top(0.0f, hh, 0.0f);
      const JPH::Vec3 bot(0.0f, -hh, 0.0f);
      constexpr float kPi = 3.14159265358979323846f;
      appendCircleLines(comWorldTransform, top, JPH::Vec3::sAxisX(), JPH::Vec3::sAxisZ(), r, 16, color,
                        maxTotalSegments, outSegments);
      appendCircleLines(comWorldTransform, bot, JPH::Vec3::sAxisX(), JPH::Vec3::sAxisZ(), r, 16, color,
                        maxTotalSegments, outSegments);
      appendArcLines(comWorldTransform, top, JPH::Vec3::sAxisX(), JPH::Vec3::sAxisY(), r, 0.0f, kPi, 8, color,
                     maxTotalSegments, outSegments);
      appendArcLines(comWorldTransform, top, JPH::Vec3::sAxisZ(), JPH::Vec3::sAxisY(), r, 0.0f, kPi, 8, color,
                     maxTotalSegments, outSegments);
      appendArcLines(comWorldTransform, bot, JPH::Vec3::sAxisX(), JPH::Vec3::sAxisY(), r, kPi, 2.0f * kPi, 8, color,
                     maxTotalSegments, outSegments);
      appendArcLines(comWorldTransform, bot, JPH::Vec3::sAxisZ(), JPH::Vec3::sAxisY(), r, kPi, 2.0f * kPi, 8, color,
                     maxTotalSegments, outSegments);
      pushSeg(outSegments, maxTotalSegments, comWorldTransform * JPH::Vec3(r, -hh, 0.0f),
              comWorldTransform * JPH::Vec3(r, hh, 0.0f), color);
      pushSeg(outSegments, maxTotalSegments, comWorldTransform * JPH::Vec3(-r, -hh, 0.0f),
              comWorldTransform * JPH::Vec3(-r, hh, 0.0f), color);
      pushSeg(outSegments, maxTotalSegments, comWorldTransform * JPH::Vec3(0.0f, -hh, r),
              comWorldTransform * JPH::Vec3(0.0f, hh, r), color);
      pushSeg(outSegments, maxTotalSegments, comWorldTransform * JPH::Vec3(0.0f, -hh, -r),
              comWorldTransform * JPH::Vec3(0.0f, hh, -r), color);
      return;
    }

    default: {
      // ConvexHull, TriangleMesh, HeightField: query Jolt triangles deterministically with per-shape cap.
      JPH::Shape::GetTrianglesContext ctx;
      const JPH::AABox queryBox = shape->GetLocalBounds().Scaled(scale);
      shape->GetTrianglesStart(ctx, queryBox, JPH::Vec3::sZero(), JPH::Quat::sIdentity(), scale);
      constexpr int kChunkTris = 64;
      std::array<JPH::Float3, kChunkTris * 3> triVerts{};
      constexpr std::uint32_t kMaxTrisPerShape = 2048u;
      std::uint32_t emittedTris = 0u;
      for (;;) {
        const int n = shape->GetTrianglesNext(ctx, kChunkTris, triVerts.data());
        if (n <= 0) break;
        for (int t = 0; t < n && emittedTris < kMaxTrisPerShape && outSegments.size() < maxTotalSegments; ++t) {
          const JPH::Float3& f0 = triVerts[static_cast<std::size_t>(t) * 3u + 0u];
          const JPH::Float3& f1 = triVerts[static_cast<std::size_t>(t) * 3u + 1u];
          const JPH::Float3& f2 = triVerts[static_cast<std::size_t>(t) * 3u + 2u];
          const JPH::RVec3 p0 = comWorldTransform * JPH::Vec3(f0.x, f0.y, f0.z);
          const JPH::RVec3 p1 = comWorldTransform * JPH::Vec3(f1.x, f1.y, f1.z);
          const JPH::RVec3 p2 = comWorldTransform * JPH::Vec3(f2.x, f2.y, f2.z);
          pushSeg(outSegments, maxTotalSegments, p0, p1, color);
          pushSeg(outSegments, maxTotalSegments, p1, p2, color);
          pushSeg(outSegments, maxTotalSegments, p2, p0, color);
          ++emittedTris;
        }
        if (emittedTris >= kMaxTrisPerShape || outSegments.size() >= maxTotalSegments) break;
      }
      return;
    }
  }
}

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace atlantis::physics

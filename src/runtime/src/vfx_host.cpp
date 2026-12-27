#include <atlantis/runtime/vfx_host.h>

#include <atlantis/asset_system/load.h>
#include <atlantis/asset_system/load_vfx.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/render_target.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <fstream>
#include <tuple>
#include <unordered_map>

namespace atlantis::runtime {
namespace {

[[nodiscard]] std::optional<std::vector<std::uint32_t>> readSpirvWords(const std::string& path) {
  if (path.empty()) return std::nullopt;
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in) return std::nullopt;
  const std::streamsize size = in.tellg();
  if (size <= 0 || (size % 4) != 0) return std::nullopt;
  in.seekg(0, std::ios::beg);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(size / 4));
  if (!in.read(reinterpret_cast<char*>(words.data()), size)) return std::nullopt;
  return words;
}

[[nodiscard]] std::array<float, 3> cross3(const std::array<float, 3>& a, const std::array<float, 3>& b) noexcept {
  return {
      a[1] * b[2] - a[2] * b[1],
      a[2] * b[0] - a[0] * b[2],
      a[0] * b[1] - a[1] * b[0],
  };
}

[[nodiscard]] float length3(const std::array<float, 3>& v) noexcept {
  return std::sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
}

[[nodiscard]] bool normalize3(std::array<float, 3>& v) noexcept {
  const float len = length3(v);
  if (!std::isfinite(len) || len <= 1e-6f) return false;
  const float inv = 1.0f / len;
  v[0] *= inv;
  v[1] *= inv;
  v[2] *= inv;
  return true;
}

[[nodiscard]] bool particleIntersectsFrustum(const std::array<float, 16>& clip,
                                             const std::array<float, 3>& center, float radius) noexcept {
  const float x = center[0];
  const float y = center[1];
  const float z = center[2];
  const auto planeOk = [&](float a, float b, float c, float d) noexcept -> bool {
    const float len = std::sqrt(a * a + b * b + c * c);
    if (len <= 1e-8f) return true;
    return (a * x + b * y + c * z + d) >= -radius * len;
  };
  const float r0[4]{clip[0], clip[4], clip[8], clip[12]};
  const float r1[4]{clip[1], clip[5], clip[9], clip[13]};
  const float r2[4]{clip[2], clip[6], clip[10], clip[14]};
  const float r3[4]{clip[3], clip[7], clip[11], clip[15]};

  if (!planeOk(r3[0] + r0[0], r3[1] + r0[1], r3[2] + r0[2], r3[3] + r0[3])) return false;
  if (!planeOk(r3[0] - r0[0], r3[1] - r0[1], r3[2] - r0[2], r3[3] - r0[3])) return false;
  if (!planeOk(r3[0] + r1[0], r3[1] + r1[1], r3[2] + r1[2], r3[3] + r1[3])) return false;
  if (!planeOk(r3[0] - r1[0], r3[1] - r1[1], r3[2] - r1[2], r3[3] - r1[3])) return false;
  if (!planeOk(r2[0], r2[1], r2[2], r2[3])) return false;
  if (!planeOk(r3[0] - r2[0], r3[1] - r2[1], r3[2] - r2[2], r3[3] - r2[3])) return false;
  return true;
}

[[nodiscard]] renderer::VfxParticleInstance packParticleInstance(const VfxSnapshotParticle& p,
                                                                 float effectiveSoftFade) noexcept {
  renderer::VfxParticleInstance inst{};
  inst.centerWidth = {p.center[0], p.center[1], p.center[2], p.width};
  if (p.renderMode == asset_system::VfxRenderMode::StretchedBillboard) {
    inst.axisOrAngleHeight = {p.velocity[0], p.velocity[1], p.velocity[2], p.height};
  } else {
    inst.axisOrAngleHeight = {p.rotation, 0.0f, 0.0f, p.height};
  }
  inst.rgbAlpha = {p.rgb[0], p.rgb[1], p.rgb[2], p.alpha};
  inst.uvRect = p.uvRect;
  inst.nextUvAndParams = {p.nextUvOffset[0], p.nextUvOffset[1], p.flipbookBlendFactor, effectiveSoftFade};
  return inst;
}

[[nodiscard]] renderer::VfxMeshInstance packMeshInstance(const VfxSnapshotParticle& p) noexcept {
  renderer::VfxMeshInstance inst{};
  inst.posScale = {p.center[0], p.center[1], p.center[2], p.width};
  inst.quatRot = p.orientation;
  inst.rgbAlpha = {p.rgb[0], p.rgb[1], p.rgb[2], p.alpha};
  inst.meshScaleRim = {p.meshScale[0], p.meshScale[1], p.meshScale[2], 0.45f};
  inst.uvRect = p.uvRect;
  return inst;
}

void buildProceduralMeshGeometry(asset_system::VfxMeshShape shape, std::vector<renderer::VfxMeshVertex>& verts,
                                 std::vector<std::uint16_t>& indices) {
  verts.clear();
  indices.clear();

  auto addOutwardFacet = [&](const std::array<float, 3>& a, const std::array<float, 3>& b,
                             const std::array<float, 3>& c, const std::array<float, 2>& uvA,
                             const std::array<float, 2>& uvB, const std::array<float, 2>& uvC) {
    const std::array<float, 3> ab{b[0] - a[0], b[1] - a[1], b[2] - a[2]};
    const std::array<float, 3> ac{c[0] - a[0], c[1] - a[1], c[2] - a[2]};
    std::array<float, 3> n = cross3(ab, ac);
    if (!normalize3(n)) n = {0.0f, 1.0f, 0.0f};
    const std::array<float, 3> mid{(a[0] + b[0] + c[0]) / 3.0f, (a[1] + b[1] + c[1]) / 3.0f,
                                   (a[2] + b[2] + c[2]) / 3.0f};
    const float dotOut = n[0] * mid[0] + n[1] * mid[1] + n[2] * mid[2];
    const auto base = static_cast<std::uint16_t>(verts.size());
    if (dotOut >= 0.0f) {
      verts.push_back({a, n, uvA});
      verts.push_back({b, n, uvB});
      verts.push_back({c, n, uvC});
    } else {
      n = {-n[0], -n[1], -n[2]};
      verts.push_back({a, n, uvA});
      verts.push_back({c, n, uvC});
      verts.push_back({b, n, uvB});
    }
    indices.push_back(base);
    indices.push_back(static_cast<std::uint16_t>(base + 1U));
    indices.push_back(static_cast<std::uint16_t>(base + 2U));
  };

  if (shape == asset_system::VfxMeshShape::Cube) {
    struct Face {
      std::array<float, 3> p[4];
      std::array<float, 3> n;
    };
    const Face faces[6] = {
        {{{-0.5f, -0.5f, 0.5f}, {0.5f, -0.5f, 0.5f}, {0.5f, 0.5f, 0.5f}, {-0.5f, 0.5f, 0.5f}}, {0.0f, 0.0f, 1.0f}},
        {{{0.5f, -0.5f, -0.5f}, {-0.5f, -0.5f, -0.5f}, {-0.5f, 0.5f, -0.5f}, {0.5f, 0.5f, -0.5f}}, {0.0f, 0.0f, -1.0f}},
        {{{0.5f, -0.5f, 0.5f}, {0.5f, -0.5f, -0.5f}, {0.5f, 0.5f, -0.5f}, {0.5f, 0.5f, 0.5f}}, {1.0f, 0.0f, 0.0f}},
        {{{-0.5f, -0.5f, -0.5f}, {-0.5f, -0.5f, 0.5f}, {-0.5f, 0.5f, 0.5f}, {-0.5f, 0.5f, -0.5f}}, {-1.0f, 0.0f, 0.0f}},
        {{{-0.5f, 0.5f, 0.5f}, {0.5f, 0.5f, 0.5f}, {0.5f, 0.5f, -0.5f}, {-0.5f, 0.5f, -0.5f}}, {0.0f, 1.0f, 0.0f}},
        {{{-0.5f, -0.5f, -0.5f}, {0.5f, -0.5f, -0.5f}, {0.5f, -0.5f, 0.5f}, {-0.5f, -0.5f, 0.5f}}, {0.0f, -1.0f, 0.0f}},
    };
    const std::array<float, 2> uvs[4] = {{0.0f, 1.0f}, {1.0f, 1.0f}, {1.0f, 0.0f}, {0.0f, 0.0f}};
    for (const auto& f : faces) {
      const auto base = static_cast<std::uint16_t>(verts.size());
      for (int i = 0; i < 4; ++i) verts.push_back({f.p[i], f.n, uvs[i]});
      indices.push_back(base);
      indices.push_back(static_cast<std::uint16_t>(base + 1U));
      indices.push_back(static_cast<std::uint16_t>(base + 2U));
      indices.push_back(base);
      indices.push_back(static_cast<std::uint16_t>(base + 2U));
      indices.push_back(static_cast<std::uint16_t>(base + 3U));
    }
    return;
  }

  if (shape == asset_system::VfxMeshShape::Octahedron) {
    const std::array<float, 3> top{0.0f, 0.65f, 0.0f};
    const std::array<float, 3> bot{0.0f, -0.65f, 0.0f};
    const std::array<float, 3> ring[4] = {
        {0.5f, 0.0f, 0.0f},
        {0.0f, 0.0f, -0.5f},
        {-0.5f, 0.0f, 0.0f},
        {0.0f, 0.0f, 0.5f},
    };
    for (int i = 0; i < 4; ++i) {
      const auto& p0 = ring[i];
      const auto& p1 = ring[(i + 1) % 4];
      addOutwardFacet(top, p0, p1, {0.5f, 0.0f}, {0.0f, 1.0f}, {1.0f, 1.0f});
      addOutwardFacet(bot, p1, p0, {0.5f, 1.0f}, {1.0f, 0.0f}, {0.0f, 0.0f});
    }
    return;
  }

  if (shape == asset_system::VfxMeshShape::Shard) {
    const std::array<float, 3> top{0.05f, 0.72f, -0.04f};
    const std::array<float, 3> bot{-0.04f, -0.58f, 0.05f};
    const float radii[6] = {0.48f, 0.34f, 0.52f, 0.36f, 0.46f, 0.32f};
    const float yOff[6] = {0.06f, -0.05f, 0.08f, -0.04f, 0.03f, -0.07f};
    std::array<float, 3> ring[6]{};
    constexpr float kTwoPi = 6.28318530718f;
    for (int i = 0; i < 6; ++i) {
      const float a = static_cast<float>(i) * (kTwoPi / 6.0f);
      ring[i] = {std::cos(a) * radii[i], yOff[i], std::sin(a) * radii[i]};
    }
    for (int i = 0; i < 6; ++i) {
      const auto& p0 = ring[i];
      const auto& p1 = ring[(i + 1) % 6];
      addOutwardFacet(top, p0, p1, {0.5f, 0.0f}, {0.0f, 1.0f}, {1.0f, 1.0f});
      addOutwardFacet(bot, p1, p0, {0.5f, 1.0f}, {1.0f, 0.0f}, {0.0f, 0.0f});
    }
    return;
  }

  // VfxMeshShape::Ring (24x8 torus lying in XZ plane).
  constexpr int kMajorSegs = 24;
  constexpr int kMinorSegs = 8;
  constexpr float kMajorR = 0.50f;
  constexpr float kMinorR = 0.10f;
  constexpr float kTwoPi = 6.28318530718f;
  for (int i = 0; i <= kMajorSegs; ++i) {
    const float uFrac = static_cast<float>(i) / static_cast<float>(kMajorSegs);
    const float u = uFrac * kTwoPi;
    const float cu = std::cos(u);
    const float su = std::sin(u);
    for (int j = 0; j <= kMinorSegs; ++j) {
      const float vFrac = static_cast<float>(j) / static_cast<float>(kMinorSegs);
      const float v = vFrac * kTwoPi;
      const float cv = std::cos(v);
      const float sv = std::sin(v);
      const std::array<float, 3> n{cu * cv, sv, su * cv};
      const std::array<float, 3> pos{cu * (kMajorR + kMinorR * cv), kMinorR * sv, su * (kMajorR + kMinorR * cv)};
      verts.push_back({pos, n, {uFrac, vFrac}});
    }
  }
  const int stride = kMinorSegs + 1;
  for (int i = 0; i < kMajorSegs; ++i) {
    for (int j = 0; j < kMinorSegs; ++j) {
      const auto i00 = static_cast<std::uint16_t>(i * stride + j);
      const auto i01 = static_cast<std::uint16_t>(i * stride + (j + 1));
      const auto i10 = static_cast<std::uint16_t>((i + 1) * stride + j);
      const auto i11 = static_cast<std::uint16_t>((i + 1) * stride + (j + 1));
      indices.push_back(i00);
      indices.push_back(i01);
      indices.push_back(i11);
      indices.push_back(i00);
      indices.push_back(i11);
      indices.push_back(i10);
    }
  }
}

}  // namespace

void VfxGpuPoolAllocator::returnRange(std::uint32_t offset, std::uint32_t count) {
  if (count == 0U) return;
  auto it = std::lower_bound(freeRanges_.begin(), freeRanges_.end(), offset,
                             [](const VfxGpuPoolFreeRange& r, std::uint32_t off) { return r.offset < off; });
  it = freeRanges_.insert(it, VfxGpuPoolFreeRange{.offset = offset, .count = count});
  if (it != freeRanges_.begin()) {
    auto prev = std::prev(it);
    if (prev->offset + prev->count == it->offset) {
      prev->count += it->count;
      it = freeRanges_.erase(it);
      it = prev;
    }
  }
  auto next = std::next(it);
  if (next != freeRanges_.end() && it->offset + it->count == next->offset) {
    it->count += next->count;
    freeRanges_.erase(next);
  }
  while (!freeRanges_.empty() && freeRanges_.back().offset + freeRanges_.back().count == highWater_) {
    highWater_ = freeRanges_.back().offset;
    freeRanges_.pop_back();
  }
}

void VfxGpuPoolAllocator::pruneDeadKeys(const std::unordered_map<std::uint64_t, bool>& aliveKeys) {
  for (auto it = slots_.begin(); it != slots_.end();) {
    if (!aliveKeys.contains(it->first)) {
      const std::uint32_t off = it->second.slotOffset;
      const std::uint32_t cnt = it->second.slotCapacity;
      it = slots_.erase(it);
      returnRange(off, cnt);
    } else {
      ++it;
    }
  }
  if (slots_.empty()) {
    freeRanges_.clear();
    highWater_ = 0U;
  }
}

void VfxGpuPoolAllocator::releaseProgramSlots(std::uint32_t programHandle) {
  for (auto it = slots_.begin(); it != slots_.end();) {
    if (it->second.programHandle == programHandle) {
      const std::uint32_t off = it->second.slotOffset;
      const std::uint32_t cnt = it->second.slotCapacity;
      it = slots_.erase(it);
      returnRange(off, cnt);
    } else {
      ++it;
    }
  }
  if (slots_.empty()) {
    freeRanges_.clear();
    highWater_ = 0U;
  }
}

std::uint32_t VfxGpuPoolAllocator::survivingStateHighWater() const noexcept {
  std::uint32_t end = 0U;
  for (const auto& [k, ps] : slots_) {
    if (!ps.forceReset) {
      end = std::max(end, ps.slotOffset + ps.slotCapacity);
    }
  }
  return end;
}

VfxGpuPoolSlot* VfxGpuPoolAllocator::acquireOrFind(std::uint64_t key, std::uint32_t programHandle,
                                                   std::uint32_t slotCapacity) {
  const std::uint32_t cap = std::max<std::uint32_t>(1U, slotCapacity);
  if (auto it = slots_.find(key); it != slots_.end()) {
    if (it->second.slotCapacity == cap && it->second.programHandle == programHandle) {
      return &it->second;
    }
    const std::uint32_t oldOff = it->second.slotOffset;
    const std::uint32_t oldCap = it->second.slotCapacity;
    slots_.erase(it);
    returnRange(oldOff, oldCap);
  }

  for (auto it = freeRanges_.begin(); it != freeRanges_.end(); ++it) {
    if (it->count >= cap) {
      const std::uint32_t off = it->offset;
      if (it->count == cap) {
        freeRanges_.erase(it);
      } else {
        it->offset += cap;
        it->count -= cap;
      }
      auto [ins, _] = slots_.emplace(key, VfxGpuPoolSlot{.slotOffset = off,
                                                         .slotCapacity = cap,
                                                         .programHandle = programHandle,
                                                         .forceReset = true});
      return &ins->second;
    }
  }

  if (cap > maxSlots_ || highWater_ > maxSlots_ - cap) {
    return nullptr;
  }
  const std::uint32_t off = highWater_;
  highWater_ += cap;
  auto [ins, _] = slots_.emplace(key, VfxGpuPoolSlot{.slotOffset = off,
                                                     .slotCapacity = cap,
                                                     .programHandle = programHandle,
                                                     .forceReset = true});
  return &ins->second;
}

const VfxGpuPoolSlot* VfxGpuPoolAllocator::find(std::uint64_t key) const noexcept {
  const auto it = slots_.find(key);
  return it != slots_.end() ? &it->second : nullptr;
}

std::uint32_t VfxGpuPoolAllocator::activeAllocatedSlots() const noexcept {
  std::uint32_t sum = 0U;
  for (const auto& [k, ps] : slots_) {
    sum += ps.slotCapacity;
  }
  return sum;
}

void VfxGpuPoolAllocator::markAllForceReset() noexcept {
  for (auto& [k, ps] : slots_) {
    ps.forceReset = true;
  }
}

void VfxGpuPoolAllocator::clear() noexcept {
  slots_.clear();
  freeRanges_.clear();
  highWater_ = 0U;
}

renderer::VfxGpuEmitterParams packVfxGpuEmitterParams(
    const VfxSnapshotGpuEmitter& g, std::uint32_t slotCapacity, bool doReset, rhi::Extent2D renderExtent,
    bool depthSampleable) noexcept {
  renderer::VfxGpuEmitterParams ep{};
  if (g.emitter == nullptr) return ep;
  const auto& em = *g.emitter;

  const float dtSec =
      static_cast<float>(g.pendingTicks) / static_cast<float>(std::max<std::uint32_t>(1U, g.tickHz));
  const float elapsedSec =
      static_cast<float>(g.instanceTick) / static_cast<float>(std::max<std::uint32_t>(1U, g.tickHz));
  std::uint32_t flags = 0U;
  if (em.space == asset_system::VfxSimulationSpace::World) flags |= kVfxGpuFlagWorldSpace;
  if (doReset) flags |= kVfxGpuFlagReset;
  if (em.renderMode == asset_system::VfxRenderMode::StretchedBillboard) flags |= kVfxGpuFlagStretched;
  if (depthSampleable && renderExtent.width > 0U && renderExtent.height > 0U) flags |= kVfxGpuFlagDepthValid;
  if (em.flipbookBlend) flags |= kVfxGpuFlagFlipbookBlend;

  const std::uint32_t shapeColBits =
      (static_cast<std::uint32_t>(em.emitShape) & 0xFU) |
      ((static_cast<std::uint32_t>(em.collisionMode) & 0xFU) << 4U) |
      ((static_cast<std::uint32_t>(em.depthCollisionMode) & 0xFU) << 8U);
  const std::uint32_t lifePacked =
      (std::min<std::uint32_t>(em.lifeTicksMin, 0xFFFFU)) |
      ((std::min<std::uint32_t>(em.lifeTicksMax, 0xFFFFU)) << 16U);

  ep.meta0 = {slotCapacity, g.spawnBegin, g.pendingSpawnCount, g.seed};
  ep.meta1 = {g.instanceTick, flags, shapeColBits, lifePacked};
  ep.emitterPosScale = {g.transform.position[0], g.transform.position[1], g.transform.position[2],
                        g.transform.scale > 0.0f ? g.transform.scale : 1.0f};
  ep.emitterNormalAndDt = {g.transform.normal[0], g.transform.normal[1], g.transform.normal[2], dtSec};
  ep.localOffsetRadius = {em.localOffset[0], em.localOffset[1], em.localOffset[2], em.shapeRadius};
  ep.coneSpeedTilt = {em.coneAngleRadians, em.speedMin, em.speedMax, em.tiltMinRadians};
  ep.tiltSizeRot = {em.tiltMaxRadians, em.sizeMin, em.sizeMax, em.rotationMinRadians};
  ep.rotAngStretch = {em.rotationMaxRadians, em.angularVelocityMin, em.angularVelocityMax, em.stretchFactor};
  ep.stretchBuoyDragHdr = {em.stretchMinLength, em.buoyancy, em.drag, g.effectiveHdrIntensity};
  ep.baseColorRgba = g.tintedBaseColorRgba;
  ep.gravityAndTime = {em.gravity[0], em.gravity[1], em.gravity[2], elapsedSec};
  ep.turbulenceAndVortex = {em.turbulenceStrength, em.turbulenceFrequency, em.turbulenceScrollSpeed,
                            em.vortexStrength};
  ep.vortexAndPlane = {em.vortexPull, em.collisionPlaneY, em.collisionBounce, em.collisionFriction};
  ep.collisionAndFlip = {em.collisionRadius, em.depthCollisionThickness, static_cast<float>(em.flipbookCols),
                         static_cast<float>(em.flipbookRows)};
  ep.depthExtentAndFlipFps = {static_cast<float>(renderExtent.width), static_cast<float>(renderExtent.height),
                              em.flipbookFps, em.softFadeMeters};
  for (std::size_t i = 0U; i < 4U; ++i) {
    ep.sizeLut[i] = {em.sizeOverLifeLut[i * 4U + 0U], em.sizeOverLifeLut[i * 4U + 1U],
                     em.sizeOverLifeLut[i * 4U + 2U], em.sizeOverLifeLut[i * 4U + 3U]};
  }
  for (std::size_t i = 0U; i < 16U; ++i) {
    ep.colorLut[i] = {em.colorOverLifeLut[i * 4U + 0U], em.colorOverLifeLut[i * 4U + 1U],
                      em.colorOverLifeLut[i * 4U + 2U], em.colorOverLifeLut[i * 4U + 3U]};
  }
  return ep;
}

void VfxHost::setShaderPaths(std::string vertexSpirvPath, std::string fragmentSpirvPath) {
  vertexSpirvPath_ = std::move(vertexSpirvPath);
  fragmentSpirvPath_ = std::move(fragmentSpirvPath);
  initFailed_ = false;
}

void VfxHost::setF2ShaderPaths(std::string softVertexSpirvPath, std::string softFragmentSpirvPath,
                               std::string ribbonVertexSpirvPath, std::string ribbonFragmentSpirvPath,
                               std::string ribbonSoftVertexSpirvPath, std::string ribbonSoftFragmentSpirvPath,
                               std::string copyVertexSpirvPath, std::string copyFragmentSpirvPath) {
  softVertexSpirvPath_ = std::move(softVertexSpirvPath);
  softFragmentSpirvPath_ = std::move(softFragmentSpirvPath);
  ribbonVertexSpirvPath_ = std::move(ribbonVertexSpirvPath);
  ribbonFragmentSpirvPath_ = std::move(ribbonFragmentSpirvPath);
  ribbonSoftVertexSpirvPath_ = std::move(ribbonSoftVertexSpirvPath);
  ribbonSoftFragmentSpirvPath_ = std::move(ribbonSoftFragmentSpirvPath);
  copyVertexSpirvPath_ = std::move(copyVertexSpirvPath);
  copyFragmentSpirvPath_ = std::move(copyFragmentSpirvPath);
  softInitFailed_ = false;
  ribbonInitFailed_ = false;
}

void VfxHost::setMeshShaderPaths(std::string meshVertexSpirvPath, std::string meshFragmentSpirvPath) {
  meshVertexSpirvPath_ = std::move(meshVertexSpirvPath);
  meshFragmentSpirvPath_ = std::move(meshFragmentSpirvPath);
  meshInitFailed_ = false;
}

void VfxHost::setGpuShaderPaths(std::string simComputeSpirvPath, std::string particleVertexSpirvPath,
                                std::string particleFragmentSpirvPath) {
  gpuSimComputeSpirvPath_ = std::move(simComputeSpirvPath);
  gpuParticleVertexSpirvPath_ = std::move(particleVertexSpirvPath);
  gpuParticleFragmentSpirvPath_ = std::move(particleFragmentSpirvPath);
  gpuInitFailed_ = false;
  const bool canOffload = hasGpuShaderPaths() && deviceComputeSupported_;
  evaluator_.setOffloadGpuComputeToDevice(canOffload);
  if (!deviceComputeSupported_) {
    gpuFallbackReason_ = VfxGpuFallbackReason::DeviceComputeUnsupported;
  } else if (!hasGpuShaderPaths()) {
    gpuFallbackReason_ = VfxGpuFallbackReason::NoShaderPaths;
  } else {
    gpuFallbackReason_ = VfxGpuFallbackReason::None;
  }
}

void VfxHost::setGiFragmentPaths(std::string particleGiFragmentSpirvPath, std::string particleSoftGiFragmentSpirvPath,
                                 std::string ribbonGiFragmentSpirvPath, std::string ribbonSoftGiFragmentSpirvPath,
                                 std::string meshGiFragmentSpirvPath, std::string gpuParticleGiFragmentSpirvPath) {
  particleGiFragmentSpirvPath_ = std::move(particleGiFragmentSpirvPath);
  softGiFragmentSpirvPath_ = std::move(particleSoftGiFragmentSpirvPath);
  ribbonGiFragmentSpirvPath_ = std::move(ribbonGiFragmentSpirvPath);
  ribbonSoftGiFragmentSpirvPath_ = std::move(ribbonSoftGiFragmentSpirvPath);
  meshGiFragmentSpirvPath_ = std::move(meshGiFragmentSpirvPath);
  gpuParticleGiFragmentSpirvPath_ = std::move(gpuParticleGiFragmentSpirvPath);
}

void VfxHost::configureDeviceCapabilities(bool computeSupported) {
  deviceComputeSupported_ = computeSupported;
  const bool canOffload = hasGpuShaderPaths() && deviceComputeSupported_ && !gpuInitFailed_;
  if (!canOffload && !evaluator_.snapshot().gpuEmitters.empty()) {
    evaluator_.fallbackGpuEmittersToCpu();
    gpuPool_.clear();
  } else {
    evaluator_.setOffloadGpuComputeToDevice(canOffload);
  }
  if (!deviceComputeSupported_) {
    gpuFallbackReason_ = VfxGpuFallbackReason::DeviceComputeUnsupported;
  } else if (!hasGpuShaderPaths()) {
    gpuFallbackReason_ = VfxGpuFallbackReason::NoShaderPaths;
  } else if (!gpuInitFailed_) {
    gpuFallbackReason_ = VfxGpuFallbackReason::None;
  }
}

void VfxHost::setAssetCatalogPath(std::string catalogPath) {
  if (assetCatalogPath_ != catalogPath) {
    assetCatalogPath_ = std::move(catalogPath);
    cachedCatalog_.reset();
  }
}

std::optional<std::uint32_t> VfxHost::registerProgram(asset_system::VfxProgram program) {
  if (asset_system::validateVfxProgram(program).isErr()) return std::nullopt;
  for (std::uint32_t i = 0U; i < kMaxPrograms; ++i) {
    auto& slot = programSlots_[i];
    if (slot.occupied) continue;
    slot.occupied = true;
    slot.program = std::move(program);
    return encodeHandle(i, slot.generation);
  }
  return std::nullopt;
}

std::optional<std::uint32_t> VfxHost::registerProgramAvfx(std::span<const std::byte> avfxBytes) {
  auto decoded = asset_system::decodeVfxArtifact(avfxBytes);
  if (decoded.isErr()) return std::nullopt;
  return registerProgram(std::move(decoded.value()));
}

std::optional<std::uint32_t> VfxHost::registerProgramFromCatalog(
    const asset_system::AssetCatalog& catalog, const std::filesystem::path& catalogDir,
    const asset_system::AssetGuid& assetGuid) {
  auto loaded = asset_system::loadVfxProgramFromCatalog(catalog, catalogDir, assetGuid);
  if (loaded.isErr()) {
    ATLANTIS_LOG_WARN("VfxHost::registerProgramFromCatalog failed: {}", asset_system::toString(loaded.error()));
    return std::nullopt;
  }
  return registerProgram(std::move(loaded.value()));
}

bool VfxHost::reloadProgram(std::uint32_t handle, asset_system::VfxProgram program) {
  if (!isValidProgramHandle(handle)) return false;
  if (asset_system::validateVfxProgram(program).isErr()) return false;
  auto& slot = programSlots_[handleIndex(handle)];
  slot.program = std::move(program);
  // Spec 0302 R2 / ADR 0337 D2: release ONLY this program's GPU pool slots so unrelated live effects stay intact.
  gpuPool_.releaseProgramSlots(handle);
  evaluator_.resetInstancesForProgram(handle, &slot.program);
  return true;
}

bool VfxHost::reloadProgramAvfx(std::uint32_t handle, std::span<const std::byte> avfxBytes) {
  if (!isValidProgramHandle(handle)) return false;
  auto decoded = asset_system::decodeVfxArtifact(avfxBytes);
  if (decoded.isErr()) {
    ATLANTIS_LOG_WARN("VfxHost::reloadProgramAvfx rejected malformed .avfx: {}",
                      asset_system::toString(decoded.error()));
    return false;
  }
  return reloadProgram(handle, std::move(decoded.value()));
}

bool VfxHost::releaseProgram(std::uint32_t handle) noexcept {
  if (!isValidProgramHandle(handle)) return false;
  evaluator_.invalidateProgram(handle);
  gpuPool_.releaseProgramSlots(handle);
  auto& slot = programSlots_[handleIndex(handle)];
  slot.occupied = false;
  slot.program = {};
  slot.generation = slot.generation >= 0xFFFU ? 1U : slot.generation + 1U;
  return true;
}

bool VfxHost::isValidProgramHandle(std::uint32_t handle) const noexcept {
  if (handle == 0U) return false;
  const std::uint32_t idx = handleIndex(handle);
  const std::uint32_t gen = handleGeneration(handle);
  if (idx >= kMaxPrograms || gen == 0U) return false;
  const auto& slot = programSlots_[idx];
  return slot.occupied && slot.generation == gen;
}

std::optional<std::uint32_t> VfxHost::registerTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                           std::span<const std::uint8_t> rgbaPixels,
                                                           bool nearestFilter) {
  if (width == 0U || height == 0U || width > kMaxTextureDim || height > kMaxTextureDim) return std::nullopt;
  const std::uint64_t expectedBytes = static_cast<std::uint64_t>(width) * static_cast<std::uint64_t>(height) * 4ULL;
  if (rgbaPixels.size() != expectedBytes) return std::nullopt;

  for (std::uint32_t i = 0U; i < kMaxTextures; ++i) {
    auto& slot = textureSlots_[i];
    if (slot.occupied) continue;
    slot.occupied = true;
    slot.nearestFilter = nearestFilter;
    slot.width = width;
    slot.height = height;
    slot.pendingPixels.assign(rgbaPixels.begin(), rgbaPixels.end());
    slot.gpuTexture.reset();
    return encodeHandle(i, slot.generation);
  }
  return std::nullopt;
}

bool VfxHost::releaseTexture(std::uint32_t handle, rhi::Device* device) {
  if (handle == 0U || !isValidTextureHandle(handle)) return false;
  auto& slot = textureSlots_[handleIndex(handle)];
  if (slot.gpuTexture) {
    if (device != nullptr) {
      static_cast<void>(device->waitIdle());
      slot.gpuTexture.reset();
    } else {
      retiredTextures_.push_back(std::move(slot.gpuTexture));
    }
  }
  slot.occupied = false;
  slot.pendingPixels.clear();
  slot.width = 0U;
  slot.height = 0U;
  slot.generation = slot.generation >= 0xFFFU ? 1U : slot.generation + 1U;
  return true;
}

bool VfxHost::isValidTextureHandle(std::uint32_t handle) const noexcept {
  if (handle == 0U) return true;
  const std::uint32_t idx = handleIndex(handle);
  const std::uint32_t gen = handleGeneration(handle);
  if (idx >= kMaxTextures || gen == 0U) return false;
  const auto& slot = textureSlots_[idx];
  return slot.occupied && slot.generation == gen;
}

void VfxHost::setSceneGeneration(std::uint64_t sceneGeneration) noexcept {
  evaluator_.setSceneGeneration(sceneGeneration);
  gpuPool_.clear();
  lastVisibleParticles_ = 0U;
  lastCpuVisibleParticles_ = 0U;
  lastGpuEstimatedVisibleParticles_ = 0U;
  lastCulledParticles_ = 0U;
  lastBlendRuns_ = 0U;
  lastAdditiveBatches_ = 0U;
  lastRibbonBatches_ = 0U;
  lastMeshBatches_ = 0U;
  lastUploadedBytes_ = 0U;
  lastSoftDegraded_ = false;
}

void VfxHost::clearInstances() noexcept {
  evaluator_.clearAll();
  gpuPool_.clear();
  lastVisibleParticles_ = 0U;
  lastCpuVisibleParticles_ = 0U;
  lastGpuEstimatedVisibleParticles_ = 0U;
  lastCulledParticles_ = 0U;
  lastBlendRuns_ = 0U;
  lastAdditiveBatches_ = 0U;
  lastRibbonBatches_ = 0U;
  lastMeshBatches_ = 0U;
  lastUploadedBytes_ = 0U;
  lastSoftDegraded_ = false;
}

std::optional<std::uint64_t> VfxHost::playOneShot(std::uint32_t programHandle, const VfxTransform& transform,
                                                  std::uint32_t seedOverride, bool useSeedOverride) {
  if (!isValidProgramHandle(programHandle)) return std::nullopt;
  const auto& slot = programSlots_[handleIndex(programHandle)];
  return evaluator_.spawnInstance(&slot.program, programHandle, transform, false, seedOverride, useSeedOverride);
}

std::optional<std::uint64_t> VfxHost::playLooping(std::uint32_t programHandle, const VfxTransform& transform,
                                                  std::uint32_t seedOverride, bool useSeedOverride) {
  if (!isValidProgramHandle(programHandle)) return std::nullopt;
  const auto& slot = programSlots_[handleIndex(programHandle)];
  return evaluator_.spawnInstance(&slot.program, programHandle, transform, true, seedOverride, useSeedOverride);
}

bool VfxHost::stop(std::uint64_t instanceHandle, VfxStopMode mode) {
  return evaluator_.stop(instanceHandle, mode);
}

bool VfxHost::setPaused(std::uint64_t instanceHandle, bool paused) noexcept {
  return evaluator_.setPaused(instanceHandle, paused);
}

bool VfxHost::setTransform(std::uint64_t instanceHandle, const VfxTransform& transform) noexcept {
  return evaluator_.setTransform(instanceHandle, transform);
}

bool VfxHost::setFloatParam(std::uint64_t instanceHandle, std::string_view paramId, float value) noexcept {
  return evaluator_.setFloatParam(instanceHandle, paramId, value);
}

bool VfxHost::setColorParam(std::uint64_t instanceHandle, std::string_view paramId,
                            const std::array<float, 3>& linearRgb) noexcept {
  return evaluator_.setColorParam(instanceHandle, paramId, linearRgb);
}

void VfxHost::stepExactTicks(std::uint32_t tickCount) {
  evaluator_.stepExactTicks(tickCount);
}

std::uint32_t VfxHost::stepFixedSeconds(double deltaSeconds) {
  return evaluator_.stepFixedSeconds(deltaSeconds);
}

VfxRuntimeStats VfxHost::stats() const noexcept {
  const auto& snap = evaluator_.snapshot();
  return VfxRuntimeStats{
      .activeInstances = snap.activeInstances,
      .activeEmitters = snap.activeEmitters,
      .liveParticles = snap.liveParticles,
      .liveRibbonPoints = snap.liveRibbonPoints,
      .visibleParticles = lastVisibleParticles_,
      .culledParticles = lastCulledParticles_,
      .peakLiveParticles = snap.peakLiveParticles,
      .lastBlendRuns = lastBlendRuns_,
      .lastAdditiveBatches = lastAdditiveBatches_,
      .lastRibbonBatches = lastRibbonBatches_,
      .lastMeshBatches = lastMeshBatches_,
      .uploadedBytes = lastUploadedBytes_,
      .spawnRejected = snap.spawnRejected,
      .subEmitterSpawns = snap.subEmitterSpawns,
      .collisionEvents = snap.collisionEvents,
      .totalTicksStepped = snap.totalTicksStepped,
      .cumulativeParticleTicks = snap.cumulativeParticleTicks,
      .softParticlesDegraded = lastSoftDegraded_,
      .cpuLiveParticles = snap.cpuLiveParticles,
      .gpuEstimatedLiveParticles = snap.gpuEstimatedLiveParticles,
      .cpuVisibleParticles = lastCpuVisibleParticles_,
      .gpuEstimatedVisibleParticles = lastGpuEstimatedVisibleParticles_,
      .gpuPoolHighWater = gpuPool_.highWater(),
      .gpuPoolCapacity = gpuPoolCapacity_,
      .gpuPoolReallocCount = gpuPoolReallocCount_,
      .gpuPoolRejectedEmitters = gpuPoolRejectedEmitters_,
      .gpuFallbackReason = gpuFallbackReason_,
  };
}

PreparedVfxViewCpu VfxHost::buildPreparedViewCpu(
    const std::array<float, 3>& cameraWorldPosition,
    const std::optional<std::array<float, 16>>& primaryFrustumClip, bool depthSampleable) const {
  PreparedVfxViewCpu out{};
  const auto& snap = evaluator_.snapshot();
  if (snap.particles.empty() && snap.ribbons.empty()) return out;

  struct BlendItem {
    std::size_t snapIndex = 0U;
    float distSq = 0.0f;
    std::uint32_t instanceOrderId = 0U;
    std::uint32_t emitterIndex = 0U;
    std::uint32_t birthSeq = 0U;
  };
  struct AdditiveItem {
    std::size_t snapIndex = 0U;
    std::uint32_t textureHandle = 0U;
    std::uint32_t renderMode = 0U;
    std::uint32_t proceduralShape = 0U;
    float lightingInfluence = 0.0f;
    float fogInfluence = 0.0f;
    std::uint32_t instanceOrderId = 0U;
    std::uint32_t emitterIndex = 0U;
    std::uint32_t birthSeq = 0U;
  };

  struct MeshItem {
    std::size_t snapIndex = 0U;
    std::uint8_t meshShape = 0U;
    asset_system::AssetGuid customMeshAssetGuid{};
    std::uint32_t textureHandle = 0U;
    float lightingInfluence = 0.0f;
    float fogInfluence = 0.0f;
    std::uint32_t instanceOrderId = 0U;
    std::uint32_t emitterIndex = 0U;
    std::uint32_t birthSeq = 0U;
  };

  std::vector<BlendItem> hardBlendItems;
  std::vector<AdditiveItem> hardAdditiveItems;
  std::vector<BlendItem> softBlendItems;
  std::vector<AdditiveItem> softAdditiveItems;
  std::vector<MeshItem> blendMeshItems;
  std::vector<MeshItem> additiveMeshItems;

  for (std::size_t i = 0U; i < snap.particles.size(); ++i) {
    const auto& p = snap.particles[i];
    if (p.alpha <= 1e-4f) {
      ++out.culledParticles;
      continue;
    }
    if (p.renderMode == asset_system::VfxRenderMode::Mesh) {
      if (p.meshShape == asset_system::VfxMeshShape::None && p.customMeshAssetGuid == asset_system::AssetGuid{}) {
        ++out.culledParticles;
        continue;
      }
      const float maxAxis = std::max({p.meshScale[0], p.meshScale[1], p.meshScale[2]});
      const float boundRadius = 0.85f * p.width * maxAxis;
      if (primaryFrustumClip.has_value() && !particleIntersectsFrustum(*primaryFrustumClip, p.center, boundRadius)) {
        ++out.culledParticles;
        continue;
      }
      const std::uint32_t texHandle =
          (p.textureSlotIndex != 0U && isValidTextureHandle(p.textureSlotIndex)) ? p.textureSlotIndex : 0U;
      const MeshItem item{
          .snapIndex = i,
          .meshShape = static_cast<std::uint8_t>(p.meshShape),
          .customMeshAssetGuid = p.customMeshAssetGuid,
          .textureHandle = texHandle,
          .lightingInfluence = p.lightingInfluence,
          .fogInfluence = p.fogInfluence,
          .instanceOrderId = p.instanceOrderId,
          .emitterIndex = p.emitterIndex,
          .birthSeq = p.birthSeq,
      };
      if (p.blendMode == asset_system::VfxBlendMode::PremultipliedAlpha) blendMeshItems.push_back(item);
      else additiveMeshItems.push_back(item);
      continue;
    }
    const float boundRadius = 0.5f * std::sqrt(p.width * p.width + p.height * p.height);
    if (primaryFrustumClip.has_value() && !particleIntersectsFrustum(*primaryFrustumClip, p.center, boundRadius)) {
      ++out.culledParticles;
      continue;
    }

    const bool wantsSoft = p.softFadeMeters > 1e-4f;
    if (wantsSoft && !depthSampleable) {
      out.softParticlesDegraded = true;
    }
    const bool useSoft = wantsSoft && depthSampleable;
    const std::uint32_t texHandle =
        (p.textureSlotIndex != 0U && isValidTextureHandle(p.textureSlotIndex)) ? p.textureSlotIndex : 0U;

    if (p.blendMode == asset_system::VfxBlendMode::PremultipliedAlpha) {
      const float dx = p.center[0] - cameraWorldPosition[0];
      const float dy = p.center[1] - cameraWorldPosition[1];
      const float dz = p.center[2] - cameraWorldPosition[2];
      const BlendItem item{
          .snapIndex = i,
          .distSq = dx * dx + dy * dy + dz * dz,
          .instanceOrderId = p.instanceOrderId,
          .emitterIndex = p.emitterIndex,
          .birthSeq = p.birthSeq,
      };
      if (useSoft) softBlendItems.push_back(item);
      else hardBlendItems.push_back(item);
    } else {
      const AdditiveItem item{
          .snapIndex = i,
          .textureHandle = texHandle,
          .renderMode = static_cast<std::uint32_t>(p.renderMode),
          .proceduralShape = static_cast<std::uint32_t>(p.proceduralShape),
          .lightingInfluence = p.lightingInfluence,
          .fogInfluence = p.fogInfluence,
          .instanceOrderId = p.instanceOrderId,
          .emitterIndex = p.emitterIndex,
          .birthSeq = p.birthSeq,
      };
      if (useSoft) softAdditiveItems.push_back(item);
      else hardAdditiveItems.push_back(item);
    }
  }

  auto sortBlend = [](std::vector<BlendItem>& items) {
    std::stable_sort(items.begin(), items.end(), [](const BlendItem& a, const BlendItem& b) {
      if (a.distSq != b.distSq) return a.distSq > b.distSq;
      return std::tie(a.instanceOrderId, a.emitterIndex, a.birthSeq) <
             std::tie(b.instanceOrderId, b.emitterIndex, b.birthSeq);
    });
  };
  auto sortAdd = [](std::vector<AdditiveItem>& items) {
    std::stable_sort(items.begin(), items.end(), [](const AdditiveItem& a, const AdditiveItem& b) {
      return std::tie(a.textureHandle, a.renderMode, a.proceduralShape, a.lightingInfluence, a.fogInfluence,
                      a.instanceOrderId, a.emitterIndex, a.birthSeq) <
             std::tie(b.textureHandle, b.renderMode, b.proceduralShape, b.lightingInfluence, b.fogInfluence,
                      b.instanceOrderId, b.emitterIndex, b.birthSeq);
    });
  };

  auto sortMesh = [](std::vector<MeshItem>& items) {
    std::stable_sort(items.begin(), items.end(), [](const MeshItem& a, const MeshItem& b) {
      return std::tie(a.customMeshAssetGuid, a.meshShape, a.textureHandle, a.lightingInfluence, a.fogInfluence,
                      a.instanceOrderId, a.emitterIndex, a.birthSeq) <
             std::tie(b.customMeshAssetGuid, b.meshShape, b.textureHandle, b.lightingInfluence, b.fogInfluence,
                      b.instanceOrderId, b.emitterIndex, b.birthSeq);
    });
  };

  sortBlend(hardBlendItems);
  sortAdd(hardAdditiveItems);
  sortBlend(softBlendItems);
  sortAdd(softAdditiveItems);
  sortMesh(blendMeshItems);
  sortMesh(additiveMeshItems);

  out.visibleMeshParticles = static_cast<std::uint32_t>(blendMeshItems.size() + additiveMeshItems.size());
  out.visibleParticles = static_cast<std::uint32_t>(
      hardBlendItems.size() + hardAdditiveItems.size() + softBlendItems.size() + softAdditiveItems.size() +
      out.visibleMeshParticles);
  out.instances.reserve(out.visibleParticles - out.visibleMeshParticles);
  out.meshInstances.reserve(out.visibleMeshParticles);

  auto emitBlendSlice = [&](const std::vector<BlendItem>& items, std::vector<PreparedVfxBlendEntry>& dest, bool soft) {
    dest.reserve(items.size());
    for (const auto& b : items) {
      const auto& p = snap.particles[b.snapIndex];
      const std::uint32_t idx = static_cast<std::uint32_t>(out.instances.size());
      out.instances.push_back(packParticleInstance(p, soft ? p.softFadeMeters : 0.0f));
      const std::uint32_t texHandle =
          (p.textureSlotIndex != 0U && isValidTextureHandle(p.textureSlotIndex)) ? p.textureSlotIndex : 0U;
      dest.push_back(PreparedVfxBlendEntry{
          .sortDistanceSq = b.distSq,
          .instanceIndex = idx,
          .renderMode = static_cast<std::uint32_t>(p.renderMode),
          .proceduralShape = static_cast<std::uint32_t>(p.proceduralShape),
          .textureHandle = texHandle,
          .lightingInfluence = p.lightingInfluence,
          .fogInfluence = p.fogInfluence,
      });
    }
  };
  auto emitAddSlice = [&](const std::vector<AdditiveItem>& items, std::vector<PreparedVfxAdditivePlan>& dest, bool soft) {
    for (const auto& a : items) {
      const auto& p = snap.particles[a.snapIndex];
      const std::uint32_t idx = static_cast<std::uint32_t>(out.instances.size());
      out.instances.push_back(packParticleInstance(p, soft ? p.softFadeMeters : 0.0f));
      if (!dest.empty() && dest.back().textureHandle == a.textureHandle &&
          dest.back().renderMode == a.renderMode && dest.back().proceduralShape == a.proceduralShape &&
          dest.back().lightingInfluence == a.lightingInfluence && dest.back().fogInfluence == a.fogInfluence) {
        ++dest.back().instanceCount;
      } else {
        dest.push_back(PreparedVfxAdditivePlan{
            .firstInstance = idx,
            .instanceCount = 1U,
            .renderMode = a.renderMode,
            .proceduralShape = a.proceduralShape,
            .textureHandle = a.textureHandle,
            .lightingInfluence = a.lightingInfluence,
            .fogInfluence = a.fogInfluence,
        });
      }
    }
  };

  emitBlendSlice(hardBlendItems, out.blendEntries, false);
  emitAddSlice(hardAdditiveItems, out.additiveBatches, false);
  emitBlendSlice(softBlendItems, out.softBlendEntries, true);
  emitAddSlice(softAdditiveItems, out.softAdditiveBatches, true);

  auto emitMeshSlice = [&](const std::vector<MeshItem>& items, std::vector<PreparedVfxMeshPlan>& dest,
                           bool premultiplied) {
    for (const auto& m : items) {
      const auto& p = snap.particles[m.snapIndex];
      const std::uint32_t idx = static_cast<std::uint32_t>(out.meshInstances.size());
      out.meshInstances.push_back(packMeshInstance(p));
      const auto shape = static_cast<asset_system::VfxMeshShape>(m.meshShape);
      if (!dest.empty() && dest.back().customMeshAssetGuid == m.customMeshAssetGuid &&
          dest.back().meshShape == shape && dest.back().textureHandle == m.textureHandle &&
          dest.back().lightingInfluence == m.lightingInfluence && dest.back().fogInfluence == m.fogInfluence) {
        ++dest.back().instanceCount;
      } else {
        dest.push_back(PreparedVfxMeshPlan{
            .firstInstance = idx,
            .instanceCount = 1U,
            .meshShape = shape,
            .customMeshAssetGuid = m.customMeshAssetGuid,
            .premultipliedAlpha = premultiplied,
            .textureHandle = m.textureHandle,
            .lightingInfluence = m.lightingInfluence,
            .fogInfluence = m.fogInfluence,
        });
      }
    }
  };
  emitMeshSlice(blendMeshItems, out.blendMeshBatches, true);
  emitMeshSlice(additiveMeshItems, out.additiveMeshBatches, false);

  // Per-view CPU Ribbon / Trail camera-facing triangle strip tessellation (Spec 0285 R4 / ADR 0322 D4).
  for (const auto& strip : snap.ribbons) {
    if (strip.points.size() < 2U) continue;

    // Filter out consecutive zero-length duplicate points while preserving strip endpoints.
    std::vector<const VfxSnapshotRibbonPoint*> pts;
    pts.reserve(strip.points.size());
    for (const auto& pt : strip.points) {
      if (!pts.empty()) {
        const auto& prev = pts.back()->position;
        const float dx = pt.position[0] - prev[0];
        const float dy = pt.position[1] - prev[1];
        const float dz = pt.position[2] - prev[2];
        if (dx * dx + dy * dy + dz * dz <= 1e-8f) continue;
      }
      pts.push_back(&pt);
    }
    if (pts.size() < 2U) continue;

    // Compute conservative bounding sphere for view frustum culling & midpoint sort distance.
    std::array<float, 3> avg{0.0f, 0.0f, 0.0f};
    for (const auto* p : pts) {
      avg[0] += p->position[0];
      avg[1] += p->position[1];
      avg[2] += p->position[2];
    }
    const float invN = 1.0f / static_cast<float>(pts.size());
    avg[0] *= invN;
    avg[1] *= invN;
    avg[2] *= invN;
    float maxRadius = 0.0f;
    for (const auto* p : pts) {
      const float dx = p->position[0] - avg[0];
      const float dy = p->position[1] - avg[1];
      const float dz = p->position[2] - avg[2];
      maxRadius = std::max(maxRadius, std::sqrt(dx * dx + dy * dy + dz * dz) + 0.5f * p->width);
    }
    if (primaryFrustumClip.has_value() && !particleIntersectsFrustum(*primaryFrustumClip, avg, maxRadius)) {
      continue;
    }

    const bool wantsSoft = strip.softFadeMeters > 1e-4f;
    if (wantsSoft && !depthSampleable) {
      out.softParticlesDegraded = true;
    }
    const bool useSoft = wantsSoft && depthSampleable;
    const float effSoft = useSoft ? strip.softFadeMeters : 0.0f;

    const std::uint32_t baseVertex = static_cast<std::uint32_t>(out.ribbonVertices.size());
    const std::uint32_t firstIndex = static_cast<std::uint32_t>(out.ribbonIndices.size());

    for (std::size_t i = 0U; i < pts.size(); ++i) {
      const auto& cur = *pts[i];
      std::array<float, 3> tangent{};
      if (i == 0U) {
        tangent = {pts[1]->position[0] - cur.position[0], pts[1]->position[1] - cur.position[1],
                   pts[1]->position[2] - cur.position[2]};
      } else if (i + 1U == pts.size()) {
        tangent = {cur.position[0] - pts[i - 1U]->position[0], cur.position[1] - pts[i - 1U]->position[1],
                   cur.position[2] - pts[i - 1U]->position[2]};
      } else {
        tangent = {pts[i + 1U]->position[0] - pts[i - 1U]->position[0],
                   pts[i + 1U]->position[1] - pts[i - 1U]->position[1],
                   pts[i + 1U]->position[2] - pts[i - 1U]->position[2]};
      }
      if (!normalize3(tangent)) {
        tangent = {0.0f, 0.0f, 1.0f};
      }

      std::array<float, 3> toCam{
          cameraWorldPosition[0] - cur.position[0],
          cameraWorldPosition[1] - cur.position[1],
          cameraWorldPosition[2] - cur.position[2],
      };
      if (!normalize3(toCam)) {
        toCam = {0.0f, 1.0f, 0.0f};
      }

      std::array<float, 3> side = cross3(toCam, tangent);
      if (length3(side) < 1e-3f) {
        // Camera-parallel fallback prevents strip collapse or NaN.
        const std::array<float, 3> ref =
            (std::fabs(tangent[1]) < 0.9f) ? std::array<float, 3>{0.0f, 1.0f, 0.0f}
                                           : std::array<float, 3>{1.0f, 0.0f, 0.0f};
        side = cross3(ref, tangent);
      }
      if (!normalize3(side)) {
        side = {1.0f, 0.0f, 0.0f};
      }

      const float halfW = 0.5f * cur.width;
      const renderer::VfxRibbonVertex vLeft{
          .positionSoftFade = {cur.position[0] - side[0] * halfW, cur.position[1] - side[1] * halfW,
                               cur.position[2] - side[2] * halfW, effSoft},
          .rgbAlpha = {cur.rgb[0], cur.rgb[1], cur.rgb[2], cur.alpha},
          .uvPad = {cur.arcLengthU, 0.0f, 0.0f, 0.0f},
      };
      const renderer::VfxRibbonVertex vRight{
          .positionSoftFade = {cur.position[0] + side[0] * halfW, cur.position[1] + side[1] * halfW,
                               cur.position[2] + side[2] * halfW, effSoft},
          .rgbAlpha = {cur.rgb[0], cur.rgb[1], cur.rgb[2], cur.alpha},
          .uvPad = {cur.arcLengthU, 1.0f, 0.0f, 0.0f},
      };
      out.ribbonVertices.push_back(vLeft);
      out.ribbonVertices.push_back(vRight);
    }

    for (std::size_t i = 0U; i + 1U < pts.size(); ++i) {
      const std::uint32_t i0 = baseVertex + static_cast<std::uint32_t>(i * 2U);
      const std::uint32_t i1 = i0 + 1U;
      const std::uint32_t i2 = i0 + 2U;
      const std::uint32_t i3 = i0 + 3U;
      out.ribbonIndices.push_back(i0);
      out.ribbonIndices.push_back(i1);
      out.ribbonIndices.push_back(i2);
      out.ribbonIndices.push_back(i2);
      out.ribbonIndices.push_back(i1);
      out.ribbonIndices.push_back(i3);
    }

    const std::uint32_t indexCount = static_cast<std::uint32_t>(out.ribbonIndices.size()) - firstIndex;
    const float dx = avg[0] - cameraWorldPosition[0];
    const float dy = avg[1] - cameraWorldPosition[1];
    const float dz = avg[2] - cameraWorldPosition[2];
    const std::uint32_t texHandle =
        (strip.textureSlotIndex != 0U && isValidTextureHandle(strip.textureSlotIndex)) ? strip.textureSlotIndex : 0U;
    const PreparedVfxRibbonPlan plan{
        .sortDistanceSq = dx * dx + dy * dy + dz * dz,
        .firstIndex = firstIndex,
        .indexCount = indexCount,
        .premultipliedAlpha = strip.blendMode == asset_system::VfxBlendMode::PremultipliedAlpha,
        .softDepthFade = useSoft,
        .textureHandle = texHandle,
        .lightingInfluence = strip.lightingInfluence,
        .fogInfluence = strip.fogInfluence,
    };
    ++out.visibleRibbonStrips;
    if (plan.premultipliedAlpha) {
      if (useSoft) out.softBlendRibbonBatches.push_back(plan);
      else out.blendRibbonBatches.push_back(plan);
    } else {
      if (useSoft) out.softAdditiveRibbonBatches.push_back(plan);
      else out.additiveRibbonBatches.push_back(plan);
    }
  }

  auto sortRibbonBlend = [](std::vector<PreparedVfxRibbonPlan>& plans) {
    std::stable_sort(plans.begin(), plans.end(), [](const PreparedVfxRibbonPlan& a, const PreparedVfxRibbonPlan& b) {
      return a.sortDistanceSq > b.sortDistanceSq;
    });
  };
  sortRibbonBlend(out.blendRibbonBatches);
  sortRibbonBlend(out.softBlendRibbonBatches);

  return out;
}

bool VfxHost::uploadPendingTexture(rhi::Device& device, TextureSlot& slot, const char* debugName) {
  if (slot.gpuTexture != nullptr) return true;
  if (slot.pendingPixels.empty()) return false;
  auto tex = device.createSampledTexture({
      .extent = {slot.width, slot.height},
      .format = rhi::SampledTextureFormat::Rgba8Srgb,
      .dimension = rhi::SampledTextureDimension::Texture2D,
      .mipLevelCount = 1U,
      .debugName = debugName,
  });
  if (tex.isErr()) return false;
  auto staging = device.createBuffer({
      .purpose = rhi::BufferPurpose::Staging,
      .sizeBytes = slot.pendingPixels.size(),
      .debugName = "vfx_tex_staging",
  });
  auto submitTarget = device.createOffscreenTarget({
      .extent = {1U, 1U},
      .debugName = "vfx_upload_target",
  });
  auto cmd = device.createCommandList();
  if (staging.isErr() || submitTarget.isErr() || cmd.isErr()) return false;
  std::memcpy(staging.value()->mappedData(), slot.pendingPixels.data(), slot.pendingPixels.size());
  auto borrowedTarget = submitTarget.value()->acquireTarget();
  if (borrowedTarget.isErr()) return false;

  render_graph::RenderGraphBuilder builder;
  const auto res = builder.declareResource("vfx-tex-upload");
  const auto pass = builder.declarePass("vfx-tex-upload");
  builder.writes(pass, res, rhi::ResourceState::TransferDestination);
  rhi::Buffer& stagingRef = *staging.value();
  rhi::SampledTexture& destRef = *tex.value();
  builder.setExecute(pass, [&stagingRef, &destRef](rhi::CommandList& c) {
    c.copyBufferToTexture(stagingRef, destRef);
  });
  const auto compiled = builder.compile();
  if (compiled.isErr()) return false;
  render_graph::execute(compiled.value(),
                        {{.resource = compiled.value().resourceAt(0),
                          .sampledTexture = &destRef,
                          .finalState = rhi::ResourceState::ShaderRead}},
                        *cmd.value());
  if (device.submit(std::move(cmd.value()), *borrowedTarget.value()).isErr() || device.waitIdle().isErr()) {
    return false;
  }

  slot.gpuTexture = std::move(tex.value());
  slot.pendingPixels.clear();
  slot.pendingPixels.shrink_to_fit();
  return true;
}

bool VfxHost::ensureBaseGpuResources(rhi::Device& device) {
  if (initFailed_) return false;
  if (quadVertexBuffer_ != nullptr && quadIndexBuffer_ != nullptr && whiteTexture_ != nullptr &&
      linearSampler_ != nullptr && nearestSampler_ != nullptr && !vertexSpirv_.empty() && !fragmentSpirv_.empty()) {
    return true;
  }

  const auto vs = readSpirvWords(vertexSpirvPath_);
  const auto fs = readSpirvWords(fragmentSpirvPath_);
  if (!vs || !fs || vs->empty() || fs->empty()) {
    ATLANTIS_LOG_WARN("VfxHost: missing compiled vfx_particle SPIR-V shaders");
    initFailed_ = true;
    return false;
  }
  vertexSpirv_ = *vs;
  fragmentSpirv_ = *fs;

  const auto verts = renderer::vfxQuadVertices();
  const auto indices = renderer::vfxQuadIndices();
  auto vb = device.createBuffer({
      .purpose = rhi::BufferPurpose::Vertex,
      .sizeBytes = verts.size() * sizeof(float),
      .debugName = "vfx_quad_vb",
  });
  auto ib = device.createBuffer({
      .purpose = rhi::BufferPurpose::Index,
      .sizeBytes = indices.size() * sizeof(std::uint16_t),
      .indexType = rhi::IndexType::Uint16,
      .debugName = "vfx_quad_ib",
  });
  auto lin = device.createSampler({
      .filter = rhi::Filter::Linear,
      .addressMode = rhi::AddressMode::ClampToEdge,
      .mipFilter = rhi::MipFilter::Nearest,
      .debugName = "vfx_linear_sampler",
  });
  auto nearSamp = device.createSampler({
      .filter = rhi::Filter::Nearest,
      .addressMode = rhi::AddressMode::ClampToEdge,
      .mipFilter = rhi::MipFilter::Nearest,
      .debugName = "vfx_nearest_sampler",
  });
  if (vb.isErr() || ib.isErr() || lin.isErr() || nearSamp.isErr()) {
    initFailed_ = true;
    return false;
  }
  std::memcpy(vb.value()->mappedData(), verts.data(), verts.size() * sizeof(float));
  std::memcpy(ib.value()->mappedData(), indices.data(), indices.size() * sizeof(std::uint16_t));

  TextureSlot whiteSlot{};
  whiteSlot.width = 1U;
  whiteSlot.height = 1U;
  whiteSlot.pendingPixels = {255U, 255U, 255U, 255U};
  if (!uploadPendingTexture(device, whiteSlot, "vfx_default_white")) {
    initFailed_ = true;
    return false;
  }

  quadVertexBuffer_ = std::move(vb.value());
  quadIndexBuffer_ = std::move(ib.value());
  linearSampler_ = std::move(lin.value());
  nearestSampler_ = std::move(nearSamp.value());
  whiteTexture_ = std::move(whiteSlot.gpuTexture);
  return true;
}

bool VfxHost::ensurePipelinePools(rhi::Device& device, std::size_t blendCount, std::size_t additiveCount,
                                  bool enableProbeGi) {
  const auto createPipe = [&](const std::vector<std::uint32_t>& fragSpirv, std::uint32_t fragSsboCount,
                              rhi::ColorBlendMode blendMode, const char* name) -> std::unique_ptr<rhi::Pipeline> {
    auto p = device.createPipeline({
        .vertexShader = {vertexSpirv_.data(), vertexSpirv_.size()},
        .fragmentShader = {fragSpirv.data(), fragSpirv.size()},
        .vertexInputLayout = renderer::vfxParticleVertexInputLayout(),
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = sizeof(renderer::VfxParticlePushConstants),
        .sampledTextureBindingCount = 1U,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = true,
        .depthWriteEnabled = false,
        .depthTestEnabled = true,
        .colorBlendMode = blendMode,
        .cullMode = rhi::CullMode::None,
        .fragmentStorageBufferCount = fragSsboCount,
        .debugName = name,
    });
    return p.isOk() ? std::move(p.value()) : nullptr;
  };

  while (blendPipelines_.size() < std::max<std::size_t>(1U, blendCount)) {
    auto p = createPipe(fragmentSpirv_, 0U, rhi::ColorBlendMode::PremultipliedAlpha, "vfx_particle_pma");
    if (!p) return false;
    blendPipelines_.push_back(std::move(p));
  }
  while (additivePipelines_.size() < std::max<std::size_t>(1U, additiveCount)) {
    auto p = createPipe(fragmentSpirv_, 0U, rhi::ColorBlendMode::Additive, "vfx_particle_additive");
    if (!p) return false;
    additivePipelines_.push_back(std::move(p));
  }
  if (enableProbeGi && !particleGiFragmentSpirvPath_.empty()) {
    if (particleGiFragmentSpirv_.empty()) {
      if (auto fs = readSpirvWords(particleGiFragmentSpirvPath_); fs && !fs->empty()) {
        particleGiFragmentSpirv_ = std::move(*fs);
      }
    }
    if (!particleGiFragmentSpirv_.empty()) {
      while (blendGiPipelines_.size() < std::max<std::size_t>(1U, blendCount)) {
        auto p = createPipe(particleGiFragmentSpirv_, 2U, rhi::ColorBlendMode::PremultipliedAlpha,
                            "vfx_particle_gi_pma");
        if (!p) break;
        blendGiPipelines_.push_back(std::move(p));
      }
      while (additiveGiPipelines_.size() < std::max<std::size_t>(1U, additiveCount)) {
        auto p = createPipe(particleGiFragmentSpirv_, 2U, rhi::ColorBlendMode::Additive, "vfx_particle_gi_additive");
        if (!p) break;
        additiveGiPipelines_.push_back(std::move(p));
      }
    }
  }
  return true;
}

bool VfxHost::ensureSoftPipelinePools(rhi::Device& device, rhi::Extent2D extent, std::size_t softBlendCount,
                                      std::size_t softAdditiveCount, bool allocateHdrTarget, bool enableProbeGi) {
  if (softInitFailed_ || extent.width == 0U || extent.height == 0U) return false;

  if (softVertexSpirv_.empty() || softFragmentSpirv_.empty() || copyVertexSpirv_.empty() || copyFragmentSpirv_.empty()) {
    const auto sv = readSpirvWords(softVertexSpirvPath_);
    const auto sf = readSpirvWords(softFragmentSpirvPath_);
    const auto cv = readSpirvWords(copyVertexSpirvPath_);
    const auto cf = readSpirvWords(copyFragmentSpirvPath_);
    if (!sv || !sf || !cv || !cf || sv->empty() || sf->empty() || cv->empty() || cf->empty()) {
      softInitFailed_ = true;
      return false;
    }
    softVertexSpirv_ = *sv;
    softFragmentSpirv_ = *sf;
    copyVertexSpirv_ = *cv;
    copyFragmentSpirv_ = *cf;
  }

  if (!softCopyPipeline_) {
    const rhi::VertexInputLayout fullscreenLayout{
        sizeof(float) * 2U, {{0U, 0U, rhi::VertexAttributeFormat::Float2}}};
    const std::array<rhi::SpecializationConstant, 1> exactLoadSpec{
        rhi::SpecializationConstant{.constantId = 0U, .value = 1U}};
    auto cp = device.createPipeline({
        .vertexShader = {copyVertexSpirv_.data(), copyVertexSpirv_.size()},
        .fragmentShader = {copyFragmentSpirv_.data(), copyFragmentSpirv_.size()},
        .vertexInputLayout = fullscreenLayout,
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = 0U,
        .sampledTextureBindingCount = 1U,
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = false,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .fragmentSpecializationConstants = exactLoadSpec,
        .debugName = "vfx_soft_hdr_copy",
    });
    if (cp.isErr()) {
      softInitFailed_ = true;
      return false;
    }
    softCopyPipeline_ = std::move(cp.value());
  }

  if (allocateHdrTarget &&
      (!softHdrTarget_ || softTargetExtent_.width != extent.width || softTargetExtent_.height != extent.height)) {
    if (softHdrTarget_) static_cast<void>(device.waitIdle());
    auto tgt = device.createHdrColorTarget({
        .extent = extent,
        .format = rhi::HdrFormat::Rgba16Float,
        .debugName = "vfx_soft_hdr_target",
    });
    if (tgt.isErr()) return false;
    softHdrTarget_ = std::move(tgt.value());
    softTargetExtent_ = extent;
  }

  const auto createSoftPipe = [&](const std::vector<std::uint32_t>& fragSpirv, std::uint32_t fragSsboCount,
                                  rhi::ColorBlendMode blendMode, const char* name) -> std::unique_ptr<rhi::Pipeline> {
    auto p = device.createPipeline({
        .vertexShader = {softVertexSpirv_.data(), softVertexSpirv_.size()},
        .fragmentShader = {fragSpirv.data(), fragSpirv.size()},
        .vertexInputLayout = renderer::vfxParticleVertexInputLayout(),
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = sizeof(renderer::VfxParticlePushConstants),
        .sampledTextureBindingCount = 2U,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = false,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .colorBlendMode = blendMode,
        .cullMode = rhi::CullMode::None,
        .fragmentStorageBufferCount = fragSsboCount,
        .debugName = name,
    });
    return p.isOk() ? std::move(p.value()) : nullptr;
  };

  while (softBlendPipelines_.size() < std::max<std::size_t>(1U, softBlendCount)) {
    auto p = createSoftPipe(softFragmentSpirv_, 0U, rhi::ColorBlendMode::PremultipliedAlpha, "vfx_particle_soft_pma");
    if (!p) return false;
    softBlendPipelines_.push_back(std::move(p));
  }
  while (softAdditivePipelines_.size() < std::max<std::size_t>(1U, softAdditiveCount)) {
    auto p = createSoftPipe(softFragmentSpirv_, 0U, rhi::ColorBlendMode::Additive, "vfx_particle_soft_additive");
    if (!p) return false;
    softAdditivePipelines_.push_back(std::move(p));
  }
  if (enableProbeGi && !softGiFragmentSpirvPath_.empty()) {
    if (softGiFragmentSpirv_.empty()) {
      if (auto fs = readSpirvWords(softGiFragmentSpirvPath_); fs && !fs->empty()) {
        softGiFragmentSpirv_ = std::move(*fs);
      }
    }
    if (!softGiFragmentSpirv_.empty()) {
      while (softBlendGiPipelines_.size() < std::max<std::size_t>(1U, softBlendCount)) {
        auto p = createSoftPipe(softGiFragmentSpirv_, 2U, rhi::ColorBlendMode::PremultipliedAlpha,
                                "vfx_particle_soft_gi_pma");
        if (!p) break;
        softBlendGiPipelines_.push_back(std::move(p));
      }
      while (softAdditiveGiPipelines_.size() < std::max<std::size_t>(1U, softAdditiveCount)) {
        auto p = createSoftPipe(softGiFragmentSpirv_, 2U, rhi::ColorBlendMode::Additive,
                                "vfx_particle_soft_gi_additive");
        if (!p) break;
        softAdditiveGiPipelines_.push_back(std::move(p));
      }
    }
  }
  return true;
}

bool VfxHost::ensureRibbonPipelinePools(rhi::Device& device, std::size_t hardBlendCount, std::size_t hardAddCount,
                                        std::size_t softBlendCount, std::size_t softAddCount, bool enableProbeGi) {
  if (ribbonInitFailed_) return false;
  if (hardBlendCount + hardAddCount > 0U && (ribbonVertexSpirv_.empty() || ribbonFragmentSpirv_.empty())) {
    const auto rv = readSpirvWords(ribbonVertexSpirvPath_);
    const auto rf = readSpirvWords(ribbonFragmentSpirvPath_);
    if (!rv || !rf || rv->empty() || rf->empty()) {
      ribbonInitFailed_ = true;
      return false;
    }
    ribbonVertexSpirv_ = *rv;
    ribbonFragmentSpirv_ = *rf;
  }
  if (softBlendCount + softAddCount > 0U && (ribbonSoftVertexSpirv_.empty() || ribbonSoftFragmentSpirv_.empty())) {
    const auto rsv = readSpirvWords(ribbonSoftVertexSpirvPath_);
    const auto rsf = readSpirvWords(ribbonSoftFragmentSpirvPath_);
    if (!rsv || !rsf || rsv->empty() || rsf->empty()) {
      ribbonInitFailed_ = true;
      return false;
    }
    ribbonSoftVertexSpirv_ = *rsv;
    ribbonSoftFragmentSpirv_ = *rsf;
  }

  const auto createHardRibbon = [&](const std::vector<std::uint32_t>& fragSpirv, std::uint32_t fragSsboCount,
                                    rhi::ColorBlendMode mode, const char* name) -> std::unique_ptr<rhi::Pipeline> {
    auto p = device.createPipeline({
        .vertexShader = {ribbonVertexSpirv_.data(), ribbonVertexSpirv_.size()},
        .fragmentShader = {fragSpirv.data(), fragSpirv.size()},
        .vertexInputLayout = renderer::vfxRibbonVertexInputLayout(),
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = sizeof(renderer::VfxRibbonPushConstants),
        .sampledTextureBindingCount = 1U,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = true,
        .depthWriteEnabled = false,
        .depthTestEnabled = true,
        .colorBlendMode = mode,
        .cullMode = rhi::CullMode::None,
        .fragmentStorageBufferCount = fragSsboCount,
        .debugName = name,
    });
    return p.isOk() ? std::move(p.value()) : nullptr;
  };
  const auto createSoftRibbon = [&](const std::vector<std::uint32_t>& fragSpirv, std::uint32_t fragSsboCount,
                                    rhi::ColorBlendMode mode, const char* name) -> std::unique_ptr<rhi::Pipeline> {
    auto p = device.createPipeline({
        .vertexShader = {ribbonSoftVertexSpirv_.data(), ribbonSoftVertexSpirv_.size()},
        .fragmentShader = {fragSpirv.data(), fragSpirv.size()},
        .vertexInputLayout = renderer::vfxRibbonVertexInputLayout(),
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = sizeof(renderer::VfxRibbonPushConstants),
        .sampledTextureBindingCount = 2U,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = false,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .colorBlendMode = mode,
        .cullMode = rhi::CullMode::None,
        .fragmentStorageBufferCount = fragSsboCount,
        .debugName = name,
    });
    return p.isOk() ? std::move(p.value()) : nullptr;
  };

  while (ribbonBlendPipelines_.size() < hardBlendCount) {
    auto p = createHardRibbon(ribbonFragmentSpirv_, 0U, rhi::ColorBlendMode::PremultipliedAlpha, "vfx_ribbon_pma");
    if (!p) return false;
    ribbonBlendPipelines_.push_back(std::move(p));
  }
  while (ribbonAdditivePipelines_.size() < hardAddCount) {
    auto p = createHardRibbon(ribbonFragmentSpirv_, 0U, rhi::ColorBlendMode::Additive, "vfx_ribbon_additive");
    if (!p) return false;
    ribbonAdditivePipelines_.push_back(std::move(p));
  }
  while (ribbonSoftBlendPipelines_.size() < softBlendCount) {
    auto p = createSoftRibbon(ribbonSoftFragmentSpirv_, 0U, rhi::ColorBlendMode::PremultipliedAlpha,
                              "vfx_ribbon_soft_pma");
    if (!p) return false;
    ribbonSoftBlendPipelines_.push_back(std::move(p));
  }
  while (ribbonSoftAdditivePipelines_.size() < softAddCount) {
    auto p = createSoftRibbon(ribbonSoftFragmentSpirv_, 0U, rhi::ColorBlendMode::Additive,
                              "vfx_ribbon_soft_additive");
    if (!p) return false;
    ribbonSoftAdditivePipelines_.push_back(std::move(p));
  }
  if (enableProbeGi && hardBlendCount + hardAddCount > 0U && !ribbonGiFragmentSpirvPath_.empty()) {
    if (ribbonGiFragmentSpirv_.empty()) {
      if (auto fs = readSpirvWords(ribbonGiFragmentSpirvPath_); fs && !fs->empty()) {
        ribbonGiFragmentSpirv_ = std::move(*fs);
      }
    }
    if (!ribbonGiFragmentSpirv_.empty()) {
      while (ribbonBlendGiPipelines_.size() < hardBlendCount) {
        auto p = createHardRibbon(ribbonGiFragmentSpirv_, 2U, rhi::ColorBlendMode::PremultipliedAlpha,
                                  "vfx_ribbon_gi_pma");
        if (!p) break;
        ribbonBlendGiPipelines_.push_back(std::move(p));
      }
      while (ribbonAdditiveGiPipelines_.size() < hardAddCount) {
        auto p = createHardRibbon(ribbonGiFragmentSpirv_, 2U, rhi::ColorBlendMode::Additive,
                                  "vfx_ribbon_gi_additive");
        if (!p) break;
        ribbonAdditiveGiPipelines_.push_back(std::move(p));
      }
    }
  }
  if (enableProbeGi && softBlendCount + softAddCount > 0U && !ribbonSoftGiFragmentSpirvPath_.empty()) {
    if (ribbonSoftGiFragmentSpirv_.empty()) {
      if (auto fs = readSpirvWords(ribbonSoftGiFragmentSpirvPath_); fs && !fs->empty()) {
        ribbonSoftGiFragmentSpirv_ = std::move(*fs);
      }
    }
    if (!ribbonSoftGiFragmentSpirv_.empty()) {
      while (ribbonSoftBlendGiPipelines_.size() < softBlendCount) {
        auto p = createSoftRibbon(ribbonSoftGiFragmentSpirv_, 2U, rhi::ColorBlendMode::PremultipliedAlpha,
                                  "vfx_ribbon_soft_gi_pma");
        if (!p) break;
        ribbonSoftBlendGiPipelines_.push_back(std::move(p));
      }
      while (ribbonSoftAdditiveGiPipelines_.size() < softAddCount) {
        auto p = createSoftRibbon(ribbonSoftGiFragmentSpirv_, 2U, rhi::ColorBlendMode::Additive,
                                  "vfx_ribbon_soft_gi_additive");
        if (!p) break;
        ribbonSoftAdditiveGiPipelines_.push_back(std::move(p));
      }
    }
  }
  return true;
}

bool VfxHost::ensureMeshGpuResources(rhi::Device& device, std::size_t blendCount, std::size_t additiveCount,
                                     std::size_t instanceCount, std::uint32_t neededShapeMask, bool enableProbeGi) {
  if (meshInitFailed_ || !hasMeshShaderPaths()) return false;
  if (meshVertexSpirv_.empty() || meshFragmentSpirv_.empty()) {
    const auto mv = readSpirvWords(meshVertexSpirvPath_);
    const auto mf = readSpirvWords(meshFragmentSpirvPath_);
    if (!mv || !mf || mv->empty() || mf->empty()) {
      ATLANTIS_LOG_WARN("VfxHost: missing compiled vfx_mesh SPIR-V shaders");
      meshInitFailed_ = true;
      return false;
    }
    meshVertexSpirv_ = *mv;
    meshFragmentSpirv_ = *mf;
  }

  for (std::size_t s = 1U; s <= 4U; ++s) {
    if ((neededShapeMask & (1U << s)) == 0U) continue;
    auto& slot = proceduralMeshes_[s];
    if (slot.vertexBuffer && slot.indexBuffer && slot.indexCount > 0U) continue;
    std::vector<renderer::VfxMeshVertex> verts;
    std::vector<std::uint16_t> indices;
    buildProceduralMeshGeometry(static_cast<asset_system::VfxMeshShape>(s), verts, indices);
    auto vb = device.createBuffer({
        .purpose = rhi::BufferPurpose::Vertex,
        .sizeBytes = verts.size() * sizeof(renderer::VfxMeshVertex),
        .debugName = "vfx_mesh_vb",
    });
    auto ib = device.createBuffer({
        .purpose = rhi::BufferPurpose::Index,
        .sizeBytes = indices.size() * sizeof(std::uint16_t),
        .indexType = rhi::IndexType::Uint16,
        .debugName = "vfx_mesh_ib",
    });
    if (vb.isErr() || ib.isErr()) return false;
    std::memcpy(vb.value()->mappedData(), verts.data(), verts.size() * sizeof(renderer::VfxMeshVertex));
    std::memcpy(ib.value()->mappedData(), indices.data(), indices.size() * sizeof(std::uint16_t));
    slot.vertexBuffer = std::move(vb.value());
    slot.indexBuffer = std::move(ib.value());
    slot.indexCount = static_cast<std::uint32_t>(indices.size());
  }

  const std::size_t neededInstBytes = std::max<std::size_t>(1U, instanceCount) * sizeof(renderer::VfxMeshInstance);
  if (meshInstanceBuffer_ == nullptr || meshInstanceBuffer_->sizeBytes() < neededInstBytes) {
    std::size_t allocBytes = std::max<std::size_t>(neededInstBytes, 64U * sizeof(renderer::VfxMeshInstance));
    if (meshInstanceBuffer_ != nullptr) {
      allocBytes = std::max(allocBytes, meshInstanceBuffer_->sizeBytes() * 2U);
      static_cast<void>(device.waitIdle());
    }
    auto buf = device.createBuffer({
        .purpose = rhi::BufferPurpose::Vertex,
        .sizeBytes = allocBytes,
        .debugName = "vfx_mesh_instances",
    });
    if (buf.isErr()) return false;
    meshInstanceBuffer_ = std::move(buf.value());
  }

  const auto createMeshPipe = [&](const std::vector<std::uint32_t>& fragSpirv, std::uint32_t fragSsboCount,
                                  rhi::ColorBlendMode mode, const char* name) -> std::unique_ptr<rhi::Pipeline> {
    auto p = device.createPipeline({
        .vertexShader = {meshVertexSpirv_.data(), meshVertexSpirv_.size()},
        .fragmentShader = {fragSpirv.data(), fragSpirv.size()},
        .vertexInputLayout = renderer::vfxMeshVertexInputLayout(),
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = sizeof(renderer::VfxMeshPushConstants),
        .sampledTextureBindingCount = 1U,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = true,
        .depthWriteEnabled = false,
        .depthTestEnabled = true,
        .colorBlendMode = mode,
        .cullMode = rhi::CullMode::Back,
        .fragmentStorageBufferCount = fragSsboCount,
        .debugName = name,
    });
    return p.isOk() ? std::move(p.value()) : nullptr;
  };

  while (meshBlendPipelines_.size() < blendCount) {
    auto p = createMeshPipe(meshFragmentSpirv_, 0U, rhi::ColorBlendMode::PremultipliedAlpha, "vfx_mesh_pma");
    if (!p) return false;
    meshBlendPipelines_.push_back(std::move(p));
  }
  while (meshAdditivePipelines_.size() < additiveCount) {
    auto p = createMeshPipe(meshFragmentSpirv_, 0U, rhi::ColorBlendMode::Additive, "vfx_mesh_additive");
    if (!p) return false;
    meshAdditivePipelines_.push_back(std::move(p));
  }
  if (enableProbeGi && !meshGiFragmentSpirvPath_.empty()) {
    if (meshGiFragmentSpirv_.empty()) {
      if (auto fs = readSpirvWords(meshGiFragmentSpirvPath_); fs && !fs->empty()) {
        meshGiFragmentSpirv_ = std::move(*fs);
      }
    }
    if (!meshGiFragmentSpirv_.empty()) {
      while (meshBlendGiPipelines_.size() < blendCount) {
        auto p = createMeshPipe(meshGiFragmentSpirv_, 2U, rhi::ColorBlendMode::PremultipliedAlpha, "vfx_mesh_gi_pma");
        if (!p) break;
        meshBlendGiPipelines_.push_back(std::move(p));
      }
      while (meshAdditiveGiPipelines_.size() < additiveCount) {
        auto p = createMeshPipe(meshGiFragmentSpirv_, 2U, rhi::ColorBlendMode::Additive, "vfx_mesh_gi_additive");
        if (!p) break;
        meshAdditiveGiPipelines_.push_back(std::move(p));
      }
    }
  }
  return true;
}

const VfxHost::ProceduralMeshGpu* VfxHost::resolveCustomMeshGpu(rhi::Device& device,
                                                                const asset_system::AssetGuid& meshGuid) {
  if (meshGuid == asset_system::AssetGuid{}) return nullptr;
  const asset_system::AssetId key = asset_system::assetKey(meshGuid);
  auto& entry = customMeshes_[key];
  if (entry.loadAttempted) {
    return (entry.gpu.vertexBuffer && entry.gpu.indexBuffer && entry.gpu.indexCount > 0U) ? &entry.gpu : nullptr;
  }
  entry.loadAttempted = true;
  if (assetCatalogPath_.empty()) return nullptr;
  if (!cachedCatalog_.has_value()) {
    auto loadedCat = asset_system::loadAssetCatalog(assetCatalogPath_);
    if (loadedCat.isErr()) return nullptr;
    cachedCatalog_.emplace(std::move(loadedCat.value()));
  }
  const auto* rec = cachedCatalog_->find(meshGuid);
  if (rec == nullptr || rec->type != asset_system::CatalogAssetType::Mesh) return nullptr;

  const std::filesystem::path catDir = std::filesystem::path(assetCatalogPath_).parent_path();
  const std::filesystem::path artPath =
      std::filesystem::path(rec->artifact).is_absolute() ? std::filesystem::path(rec->artifact) : (catDir / rec->artifact);
  const std::filesystem::path metaPath =
      std::filesystem::path(rec->metadata).is_absolute() ? std::filesystem::path(rec->metadata) : (catDir / rec->metadata);
  auto loadedMesh = asset_system::loadStaticMeshAsset(artPath.string(), metaPath.string());
  if (loadedMesh.isErr()) {
    ATLANTIS_LOG_WARN("VfxHost: failed to load custom VFX StaticMesh {}", asset_system::toString(meshGuid));
    return nullptr;
  }

  const auto& md = loadedMesh.value();
  const std::uint32_t stride = md.vertexStrideBytes();
  const std::uint32_t vCount = md.vertexCount();
  if (vCount == 0U || md.indexCount() == 0U || stride < asset_system::kMeshArtifactNormalOffsetBytes + 12U) {
    return nullptr;
  }

  std::vector<renderer::VfxMeshVertex> verts(vCount);
  const std::byte* raw = md.vertexBytes().data();
  for (std::uint32_t i = 0U; i < vCount; ++i) {
    const std::byte* base = raw + static_cast<std::size_t>(i) * stride;
    std::memcpy(verts[i].position.data(), base + asset_system::kMeshArtifactPositionOffsetBytes, sizeof(float) * 3U);
    std::memcpy(verts[i].normal.data(), base + asset_system::kMeshArtifactNormalOffsetBytes, sizeof(float) * 3U);
    std::memcpy(verts[i].uv.data(), base + asset_system::kMeshArtifactUv0OffsetBytes, sizeof(float) * 2U);
  }

  auto vb = device.createBuffer({
      .purpose = rhi::BufferPurpose::Vertex,
      .sizeBytes = verts.size() * sizeof(renderer::VfxMeshVertex),
      .debugName = "vfx_custom_mesh_vb",
  });
  if (vb.isErr()) return nullptr;
  std::memcpy(vb.value()->mappedData(), verts.data(), verts.size() * sizeof(renderer::VfxMeshVertex));

  std::unique_ptr<rhi::Buffer> ibPtr;
  if (md.indexType() == asset_system::MeshIndexType::Uint32) {
    const auto& idx32 = md.indices32();
    auto ib = device.createBuffer({
        .purpose = rhi::BufferPurpose::Index,
        .sizeBytes = idx32.size() * sizeof(std::uint32_t),
        .indexType = rhi::IndexType::Uint32,
        .debugName = "vfx_custom_mesh_ib32",
    });
    if (ib.isErr()) return nullptr;
    std::memcpy(ib.value()->mappedData(), idx32.data(), idx32.size() * sizeof(std::uint32_t));
    ibPtr = std::move(ib.value());
  } else {
    const auto& idx16 = md.indices();
    auto ib = device.createBuffer({
        .purpose = rhi::BufferPurpose::Index,
        .sizeBytes = idx16.size() * sizeof(std::uint16_t),
        .indexType = rhi::IndexType::Uint16,
        .debugName = "vfx_custom_mesh_ib16",
    });
    if (ib.isErr()) return nullptr;
    std::memcpy(ib.value()->mappedData(), idx16.data(), idx16.size() * sizeof(std::uint16_t));
    ibPtr = std::move(ib.value());
  }

  entry.gpu.vertexBuffer = std::move(vb.value());
  entry.gpu.indexBuffer = std::move(ibPtr);
  entry.gpu.indexCount = md.indexCount();
  return &entry.gpu;
}

bool VfxHost::ensureGpuComputeResources(rhi::Device& device, rhi::Extent2D extent, std::size_t emitterCount,
                                        std::uint32_t totalSlots, std::size_t blendTexCount, std::size_t addTexCount,
                                        std::uint32_t survivingHighWater, rhi::Buffer*& outPrevStateBuffer,
                                        rhi::ResourceState& outPrevStateIncoming, std::size_t& outMigrateBytes,
                                        bool& outBuffersRecreated, bool allocateHdrTarget, bool enableProbeGi) {
  outPrevStateBuffer = nullptr;
  outPrevStateIncoming = rhi::ResourceState::Undefined;
  outMigrateBytes = 0U;
  outBuffersRecreated = false;
  if (gpuInitFailed_ || !hasGpuShaderPaths() || !device.computeCapabilities().supported) return false;
  if (extent.width == 0U || extent.height == 0U) return false;

  if (gpuSimComputeSpirv_.empty() || gpuParticleVertexSpirv_.empty() || gpuParticleFragmentSpirv_.empty() ||
      copyVertexSpirv_.empty() || copyFragmentSpirv_.empty()) {
    const auto cs = readSpirvWords(gpuSimComputeSpirvPath_);
    const auto vs = readSpirvWords(gpuParticleVertexSpirvPath_);
    const auto fs = readSpirvWords(gpuParticleFragmentSpirvPath_);
    const auto cv = copyVertexSpirv_.empty() ? readSpirvWords(copyVertexSpirvPath_) : std::optional(copyVertexSpirv_);
    const auto cf =
        copyFragmentSpirv_.empty() ? readSpirvWords(copyFragmentSpirvPath_) : std::optional(copyFragmentSpirv_);
    if (!cs || !vs || !fs || !cv || !cf || cs->empty() || vs->empty() || fs->empty() || cv->empty() || cf->empty()) {
      ATLANTIS_LOG_WARN("VfxHost: missing compiled vfx_gpu SPIR-V shaders; falling back to CPU");
      gpuInitFailed_ = true;
      gpuFallbackReason_ = VfxGpuFallbackReason::ShaderLoadFailed;
      return false;
    }
    gpuSimComputeSpirv_ = *cs;
    gpuParticleVertexSpirv_ = *vs;
    gpuParticleFragmentSpirv_ = *fs;
    copyVertexSpirv_ = *cv;
    copyFragmentSpirv_ = *cf;
  }

  if (!gpuSimPipeline_) {
    const std::array<rhi::ComputeBindingDesc, 6> bindings{
        rhi::ComputeBindingDesc{.binding = 0U, .type = rhi::ComputeDescriptorType::UniformBuffer},
        rhi::ComputeBindingDesc{.binding = 1U, .type = rhi::ComputeDescriptorType::SampledTexture},
        rhi::ComputeBindingDesc{.binding = 2U, .type = rhi::ComputeDescriptorType::StorageBuffer},
        rhi::ComputeBindingDesc{.binding = 3U, .type = rhi::ComputeDescriptorType::StorageBuffer},
        rhi::ComputeBindingDesc{.binding = 4U, .type = rhi::ComputeDescriptorType::StorageBuffer},
        rhi::ComputeBindingDesc{.binding = 5U, .type = rhi::ComputeDescriptorType::StorageBuffer},
    };
    auto cp = device.createComputePipeline({
        .computeShader = {gpuSimComputeSpirv_.data(), gpuSimComputeSpirv_.size()},
        .bindings = bindings,
        .pushConstantSizeBytes = sizeof(renderer::VfxGpuSimPushConstants),
        .debugName = "vfx_gpu_sim_compute",
    });
    if (cp.isErr()) {
      gpuInitFailed_ = true;
      gpuFallbackReason_ = VfxGpuFallbackReason::PipelineInitFailed;
      return false;
    }
    gpuSimPipeline_ = std::move(cp.value());
  }

  if (!gpuCopyPipeline_) {
    const rhi::VertexInputLayout fullscreenLayout{
        sizeof(float) * 2U, {{0U, 0U, rhi::VertexAttributeFormat::Float2}}};
    const std::array<rhi::SpecializationConstant, 1> exactLoadSpec{
        rhi::SpecializationConstant{.constantId = 0U, .value = 1U}};
    auto cp = device.createPipeline({
        .vertexShader = {copyVertexSpirv_.data(), copyVertexSpirv_.size()},
        .fragmentShader = {copyFragmentSpirv_.data(), copyFragmentSpirv_.size()},
        .vertexInputLayout = fullscreenLayout,
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 0U,
        .sampledTextureBindingCount = 1U,
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = true,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .fragmentSpecializationConstants = exactLoadSpec,
        .debugName = "vfx_gpu_hdr_copy",
    });
    if (cp.isErr()) {
      gpuInitFailed_ = true;
      gpuFallbackReason_ = VfxGpuFallbackReason::PipelineInitFailed;
      return false;
    }
    gpuCopyPipeline_ = std::move(cp.value());
  }

  if (allocateHdrTarget &&
      (!gpuHdrTarget_ || gpuTargetExtent_.width != extent.width || gpuTargetExtent_.height != extent.height)) {
    if (gpuHdrTarget_) static_cast<void>(device.waitIdle());
    auto tgt = device.createHdrColorTarget({
        .extent = extent,
        .format = rhi::HdrFormat::Rgba16Float,
        .debugName = "vfx_gpu_hdr_target",
    });
    if (tgt.isErr()) {
      gpuInitFailed_ = true;
      gpuFallbackReason_ = VfxGpuFallbackReason::PipelineInitFailed;
      return false;
    }
    gpuHdrTarget_ = std::move(tgt.value());
    gpuTargetExtent_ = extent;
  }

  const std::size_t neededParamBytes = std::max<std::size_t>(1U, emitterCount) * sizeof(renderer::VfxGpuEmitterParams);
  if (!gpuParamsBuffer_ || gpuParamsBuffer_->sizeBytes() < neededParamBytes) {
    if (gpuParamsBuffer_) static_cast<void>(device.waitIdle());
    const std::size_t allocBytes = std::max<std::size_t>(neededParamBytes, 8U * sizeof(renderer::VfxGpuEmitterParams));
    auto pb = device.createBuffer({
        .purpose = rhi::BufferPurpose::Storage,
        .sizeBytes = allocBytes,
        .debugName = "vfx_gpu_emitter_params",
    });
    if (pb.isErr()) {
      gpuInitFailed_ = true;
      gpuFallbackReason_ = VfxGpuFallbackReason::PipelineInitFailed;
      return false;
    }
    gpuParamsBuffer_ = std::move(pb.value());
  }

  const std::size_t neededIndirect = std::max<std::size_t>(1U, emitterCount);
  if (!gpuIndirectBuffer_ || !gpuIndirectInitBuffer_ || gpuIndirectCapacity_ < neededIndirect) {
    if (gpuIndirectBuffer_ || gpuIndirectInitBuffer_) static_cast<void>(device.waitIdle());
    const std::size_t allocCmds = std::max<std::size_t>(neededIndirect, 8U);
    const std::size_t bytes = allocCmds * sizeof(renderer::VfxDrawIndexedIndirectCommand);
    auto indBuf = device.createBuffer({
        .purpose = rhi::BufferPurpose::IndirectStorage,
        .sizeBytes = bytes,
        .memoryUsage = rhi::BufferMemoryUsage::DeviceLocal,
        .debugName = "vfx_gpu_indirect_args",
    });
    auto initBuf = device.createBuffer({
        .purpose = rhi::BufferPurpose::Staging,
        .sizeBytes = bytes,
        .debugName = "vfx_gpu_indirect_init",
    });
    if (indBuf.isErr() || initBuf.isErr()) {
      gpuInitFailed_ = true;
      gpuFallbackReason_ = VfxGpuFallbackReason::PipelineInitFailed;
      return false;
    }
    std::vector<renderer::VfxDrawIndexedIndirectCommand> templates(allocCmds);
    std::memcpy(initBuf.value()->mappedData(), templates.data(), bytes);
    gpuIndirectBuffer_ = std::move(indBuf.value());
    gpuIndirectInitBuffer_ = std::move(initBuf.value());
    gpuIndirectCapacity_ = allocCmds;
  }

  const std::uint32_t neededSlots = std::max<std::uint32_t>(totalSlots, 64U);
  if (!gpuStateBuffer_ || !gpuInstanceBuffer_ || gpuPoolCapacity_ < neededSlots) {
    if (gpuStateBuffer_ || gpuInstanceBuffer_) static_cast<void>(device.waitIdle());
    const std::uint32_t maxSlots = gpuPool_.maxSlots();
    std::uint32_t allocSlots = std::max<std::uint32_t>(neededSlots, std::min<std::uint32_t>(1024U, maxSlots));
    if (gpuPoolCapacity_ > 0U) {
      const std::uint64_t doubled = static_cast<std::uint64_t>(gpuPoolCapacity_) * 2ULL;
      allocSlots = std::max<std::uint32_t>(allocSlots, static_cast<std::uint32_t>(std::min<std::uint64_t>(doubled, maxSlots)));
    }
    if (neededSlots <= maxSlots && allocSlots > maxSlots) allocSlots = maxSlots;
    auto sb = device.createBuffer({
        .purpose = rhi::BufferPurpose::StorageReadWrite,
        .sizeBytes = static_cast<std::size_t>(allocSlots) * sizeof(renderer::VfxGpuParticleState),
        .memoryUsage = rhi::BufferMemoryUsage::DeviceLocal,
        .debugName = "vfx_gpu_particle_states",
    });
    auto ib = device.createBuffer({
        .purpose = rhi::BufferPurpose::StorageReadWrite,
        .sizeBytes = static_cast<std::size_t>(allocSlots) * sizeof(renderer::VfxParticleInstance),
        .memoryUsage = rhi::BufferMemoryUsage::DeviceLocal,
        .debugName = "vfx_gpu_particle_instances",
    });
    if (sb.isErr() || ib.isErr()) {
      gpuInitFailed_ = true;
      gpuFallbackReason_ = VfxGpuFallbackReason::PipelineInitFailed;
      return false;
    }
    // Spec 0302 R2 / ADR 0337 D2: keep prior gpuStateBuffer alive for one frame so RenderGraph can
    // migrate surviving emitters' particle states into the resized buffer without resetting them.
    if (gpuStateBuffer_ != nullptr && gpuStateIncoming_ != rhi::ResourceState::Undefined && survivingHighWater > 0U) {
      const std::uint32_t copySlots = std::min(gpuPoolCapacity_, survivingHighWater);
      outMigrateBytes = static_cast<std::size_t>(copySlots) * sizeof(renderer::VfxGpuParticleState);
      outPrevStateIncoming = gpuStateIncoming_;
      retiredGpuStateBuffer_ = std::move(gpuStateBuffer_);
      outPrevStateBuffer = retiredGpuStateBuffer_.get();
    }
    if (gpuPoolCapacity_ > 0U) {
      ++gpuPoolReallocCount_;
    }
    gpuStateBuffer_ = std::move(sb.value());
    gpuInstanceBuffer_ = std::move(ib.value());
    gpuPoolCapacity_ = allocSlots;
    gpuStateIncoming_ = rhi::ResourceState::Undefined;
    outBuffersRecreated = true;
  }

  const auto createGpuDrawPipe = [&](const std::vector<std::uint32_t>& fragSpirv, std::uint32_t fragSsboCount,
                                     rhi::ColorBlendMode mode, const char* name) -> std::unique_ptr<rhi::Pipeline> {
    auto p = device.createPipeline({
        .vertexShader = {gpuParticleVertexSpirv_.data(), gpuParticleVertexSpirv_.size()},
        .fragmentShader = {fragSpirv.data(), fragSpirv.size()},
        .vertexInputLayout = renderer::vfxGpuParticleVertexInputLayout(),
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = sizeof(renderer::VfxParticlePushConstants),
        .sampledTextureBindingCount = 1U,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = true,
        .depthWriteEnabled = false,
        .depthTestEnabled = true,
        .colorBlendMode = mode,
        .cullMode = rhi::CullMode::None,
        .hasVertexStorageBuffer = true,
        .fragmentStorageBufferCount = fragSsboCount,
        .debugName = name,
    });
    return p.isOk() ? std::move(p.value()) : nullptr;
  };

  while (gpuBlendPipelines_.size() < std::max<std::size_t>(1U, blendTexCount)) {
    auto p = createGpuDrawPipe(gpuParticleFragmentSpirv_, 0U, rhi::ColorBlendMode::PremultipliedAlpha,
                               "vfx_gpu_particle_pma");
    if (!p) {
      gpuInitFailed_ = true;
      gpuFallbackReason_ = VfxGpuFallbackReason::PipelineInitFailed;
      return false;
    }
    gpuBlendPipelines_.push_back(std::move(p));
  }
  while (gpuAdditivePipelines_.size() < std::max<std::size_t>(1U, addTexCount)) {
    auto p = createGpuDrawPipe(gpuParticleFragmentSpirv_, 0U, rhi::ColorBlendMode::Additive,
                               "vfx_gpu_particle_additive");
    if (!p) {
      gpuInitFailed_ = true;
      gpuFallbackReason_ = VfxGpuFallbackReason::PipelineInitFailed;
      return false;
    }
    gpuAdditivePipelines_.push_back(std::move(p));
  }
  if (enableProbeGi && !gpuParticleGiFragmentSpirvPath_.empty()) {
    if (gpuParticleGiFragmentSpirv_.empty()) {
      if (auto fs = readSpirvWords(gpuParticleGiFragmentSpirvPath_); fs && !fs->empty()) {
        gpuParticleGiFragmentSpirv_ = std::move(*fs);
      }
    }
    if (!gpuParticleGiFragmentSpirv_.empty()) {
      while (gpuBlendGiPipelines_.size() < std::max<std::size_t>(1U, blendTexCount)) {
        auto p = createGpuDrawPipe(gpuParticleGiFragmentSpirv_, 2U, rhi::ColorBlendMode::PremultipliedAlpha,
                                   "vfx_gpu_particle_gi_pma");
        if (!p) break;
        gpuBlendGiPipelines_.push_back(std::move(p));
      }
      while (gpuAdditiveGiPipelines_.size() < std::max<std::size_t>(1U, addTexCount)) {
        auto p = createGpuDrawPipe(gpuParticleGiFragmentSpirv_, 2U, rhi::ColorBlendMode::Additive,
                                   "vfx_gpu_particle_gi_additive");
        if (!p) break;
        gpuAdditiveGiPipelines_.push_back(std::move(p));
      }
    }
  }
  return true;
}

bool VfxHost::ensureInstanceBuffer(rhi::Device& device, std::size_t instanceCount) {
  const std::size_t neededBytes = std::max<std::size_t>(1U, instanceCount) * sizeof(renderer::VfxParticleInstance);
  if (instanceBuffer_ != nullptr && instanceBuffer_->sizeBytes() >= neededBytes) return true;

  std::size_t allocBytes = std::max<std::size_t>(neededBytes, 64U * sizeof(renderer::VfxParticleInstance));
  if (instanceBuffer_ != nullptr) {
    allocBytes = std::max(allocBytes, instanceBuffer_->sizeBytes() * 2U);
    static_cast<void>(device.waitIdle());
  }
  auto buf = device.createBuffer({
      .purpose = rhi::BufferPurpose::Vertex,
      .sizeBytes = allocBytes,
      .debugName = "vfx_particle_instances",
  });
  if (buf.isErr()) return false;
  instanceBuffer_ = std::move(buf.value());
  return true;
}

bool VfxHost::ensureRibbonBuffers(rhi::Device& device, std::size_t vertexCount, std::size_t indexCount) {
  const std::size_t neededVb = vertexCount * sizeof(renderer::VfxRibbonVertex);
  const std::size_t neededIb = indexCount * sizeof(std::uint32_t);
  if (ribbonVertexBuffer_ == nullptr || ribbonVertexBuffer_->sizeBytes() < neededVb) {
    std::size_t allocVb = std::max<std::size_t>(neededVb, 256U * sizeof(renderer::VfxRibbonVertex));
    if (ribbonVertexBuffer_ != nullptr) {
      allocVb = std::max(allocVb, ribbonVertexBuffer_->sizeBytes() * 2U);
      static_cast<void>(device.waitIdle());
    }
    auto vb = device.createBuffer({
        .purpose = rhi::BufferPurpose::Vertex,
        .sizeBytes = allocVb,
        .debugName = "vfx_ribbon_vb",
    });
    if (vb.isErr()) return false;
    ribbonVertexBuffer_ = std::move(vb.value());
  }
  if (ribbonIndexBuffer_ == nullptr || ribbonIndexBuffer_->sizeBytes() < neededIb) {
    std::size_t allocIb = std::max<std::size_t>(neededIb, 768U * sizeof(std::uint32_t));
    if (ribbonIndexBuffer_ != nullptr) {
      allocIb = std::max(allocIb, ribbonIndexBuffer_->sizeBytes() * 2U);
      static_cast<void>(device.waitIdle());
    }
    auto ib = device.createBuffer({
        .purpose = rhi::BufferPurpose::Index,
        .sizeBytes = allocIb,
        .indexType = rhi::IndexType::Uint32,
        .debugName = "vfx_ribbon_ib",
    });
    if (ib.isErr()) return false;
    ribbonIndexBuffer_ = std::move(ib.value());
  }
  return true;
}

std::optional<renderer::VfxRenderInput> VfxHost::prepareForFrame(
    rhi::Device& device, const std::array<float, 3>& cameraWorldPosition,
    const std::optional<std::array<float, 16>>& primaryFrustumClip, rhi::Extent2D renderExtent,
    bool depthSampleable, rhi::HdrColorTarget* externalTransientHdr, bool enableProbeGi) {
  ATL_PROFILE_SCOPE("VfxHost::prepareForFrame");
  if (!retiredTextures_.empty() || retiredGpuStateBuffer_ != nullptr) {
    static_cast<void>(device.waitIdle());
    retiredTextures_.clear();
    retiredGpuStateBuffer_.reset();
  }

  // Spec 0302 R5 / ADR 0337 D4: permanently fall back active GPU emitters to CPU if compute is unavailable.
  if (!evaluator_.snapshot().gpuEmitters.empty()) {
    if (!device.computeCapabilities().supported) {
      deviceComputeSupported_ = false;
      gpuFallbackReason_ = VfxGpuFallbackReason::DeviceComputeUnsupported;
      evaluator_.fallbackGpuEmittersToCpu();
      gpuPool_.clear();
    } else if (!hasGpuShaderPaths()) {
      gpuFallbackReason_ = VfxGpuFallbackReason::NoShaderPaths;
      evaluator_.fallbackGpuEmittersToCpu();
      gpuPool_.clear();
    } else if (gpuInitFailed_) {
      evaluator_.fallbackGpuEmittersToCpu();
      gpuPool_.clear();
    } else if (!depthSampleable || renderExtent.width == 0U || renderExtent.height == 0U) {
      gpuFallbackReason_ = VfxGpuFallbackReason::DepthNotSampleable;
    }
  }

  const auto& snap = evaluator_.snapshot();
  const bool wantsGpu = !snap.gpuEmitters.empty() && hasGpuShaderPaths() && !gpuInitFailed_ &&
                        deviceComputeSupported_ && device.computeCapabilities().supported && depthSampleable &&
                        renderExtent.width > 0U && renderExtent.height > 0U;

  if (snap.particles.empty() && snap.ribbons.empty() && !wantsGpu) {
    lastVisibleParticles_ = 0U;
    lastCpuVisibleParticles_ = 0U;
    lastGpuEstimatedVisibleParticles_ = 0U;
    lastCulledParticles_ = 0U;
    lastBlendRuns_ = 0U;
    lastAdditiveBatches_ = 0U;
    lastRibbonBatches_ = 0U;
    lastMeshBatches_ = 0U;
    lastUploadedBytes_ = 0U;
    lastSoftDegraded_ = false;
    return std::nullopt;
  }

  const bool canRunSoft =
      depthSampleable && renderExtent.width > 0U && renderExtent.height > 0U && hasSoftShaderPaths() && !softInitFailed_;
  const PreparedVfxViewCpu cpu = buildPreparedViewCpu(cameraWorldPosition, primaryFrustumClip, canRunSoft);
  std::uint32_t gpuEstimatedVisible = 0U;
  if (wantsGpu) {
    for (const auto& g : snap.gpuEmitters) gpuEstimatedVisible += g.estimatedLiveParticles;
  }
  lastCpuVisibleParticles_ = cpu.visibleParticles;
  lastGpuEstimatedVisibleParticles_ = gpuEstimatedVisible;
  lastVisibleParticles_ = cpu.visibleParticles + gpuEstimatedVisible;
  lastCulledParticles_ = cpu.culledParticles;
  lastSoftDegraded_ = cpu.softParticlesDegraded;
  if (cpu.instances.empty() && cpu.ribbonVertices.empty() && cpu.meshInstances.empty() && !wantsGpu) {
    lastBlendRuns_ = 0U;
    lastAdditiveBatches_ = 0U;
    lastRibbonBatches_ = 0U;
    lastMeshBatches_ = 0U;
    lastUploadedBytes_ = 0U;
    return std::nullopt;
  }

  if (!ensureBaseGpuResources(device)) return std::nullopt;
  if (!ensureInstanceBuffer(device, cpu.instances.size())) return std::nullopt;

  auto assignSlots = [](const auto& list, auto getKey) {
    std::unordered_map<std::uint32_t, std::size_t> map;
    for (const auto& item : list) {
      const std::uint32_t k = getKey(item);
      if (!map.contains(k)) {
        const std::size_t idx = map.size();
        map.emplace(k, idx);
      }
    }
    return map;
  };

  auto blendPipeSlot = assignSlots(cpu.blendEntries, [](const auto& x) { return x.textureHandle; });
  auto addPipeSlot = assignSlots(cpu.additiveBatches, [](const auto& x) { return x.textureHandle; });
  auto softBlendPipeSlot = assignSlots(cpu.softBlendEntries, [](const auto& x) { return x.textureHandle; });
  auto softAddPipeSlot = assignSlots(cpu.softAdditiveBatches, [](const auto& x) { return x.textureHandle; });

  if (!ensurePipelinePools(device, blendPipeSlot.size(), addPipeSlot.size(), enableProbeGi)) return std::nullopt;

  const bool needsSoftPass = !cpu.softBlendEntries.empty() || !cpu.softAdditiveBatches.empty() ||
                             !cpu.softBlendRibbonBatches.empty() || !cpu.softAdditiveRibbonBatches.empty();
  if (needsSoftPass) {
    if (!ensureSoftPipelinePools(device, renderExtent, softBlendPipeSlot.size(), softAddPipeSlot.size(),
                                 externalTransientHdr == nullptr, enableProbeGi)) {
      return std::nullopt;
    }
  }

  const bool hasRibbons = !cpu.ribbonVertices.empty() && !cpu.ribbonIndices.empty();
  auto ribBlendSlot = assignSlots(cpu.blendRibbonBatches, [](const auto& x) { return x.textureHandle; });
  auto ribAddSlot = assignSlots(cpu.additiveRibbonBatches, [](const auto& x) { return x.textureHandle; });
  auto ribSoftBlendSlot = assignSlots(cpu.softBlendRibbonBatches, [](const auto& x) { return x.textureHandle; });
  auto ribSoftAddSlot = assignSlots(cpu.softAdditiveRibbonBatches, [](const auto& x) { return x.textureHandle; });
  if (hasRibbons) {
    if (!ensureRibbonBuffers(device, cpu.ribbonVertices.size(), cpu.ribbonIndices.size())) return std::nullopt;
    if (!ensureRibbonPipelinePools(device, ribBlendSlot.size(), ribAddSlot.size(), ribSoftBlendSlot.size(),
                                   ribSoftAddSlot.size(), enableProbeGi)) {
      return std::nullopt;
    }
  }

  bool hasMeshes = !cpu.meshInstances.empty();
  auto meshBlendSlot = assignSlots(cpu.blendMeshBatches, [](const auto& x) { return x.textureHandle; });
  auto meshAddSlot = assignSlots(cpu.additiveMeshBatches, [](const auto& x) { return x.textureHandle; });
  if (hasMeshes) {
    std::uint32_t neededShapeMask = 0U;
    for (const auto& b : cpu.blendMeshBatches) {
      if (b.customMeshAssetGuid != asset_system::AssetGuid{}) {
        if (resolveCustomMeshGpu(device, b.customMeshAssetGuid) == nullptr) {
          const auto fb = b.meshShape != asset_system::VfxMeshShape::None ? b.meshShape : asset_system::VfxMeshShape::Cube;
          neededShapeMask |= (1U << static_cast<std::uint32_t>(fb));
        }
      } else {
        neededShapeMask |= (1U << static_cast<std::uint32_t>(b.meshShape));
      }
    }
    for (const auto& b : cpu.additiveMeshBatches) {
      if (b.customMeshAssetGuid != asset_system::AssetGuid{}) {
        if (resolveCustomMeshGpu(device, b.customMeshAssetGuid) == nullptr) {
          const auto fb = b.meshShape != asset_system::VfxMeshShape::None ? b.meshShape : asset_system::VfxMeshShape::Cube;
          neededShapeMask |= (1U << static_cast<std::uint32_t>(fb));
        }
      } else {
        neededShapeMask |= (1U << static_cast<std::uint32_t>(b.meshShape));
      }
    }
    if (!ensureMeshGpuResources(device, meshBlendSlot.size(), meshAddSlot.size(), cpu.meshInstances.size(),
                                neededShapeMask, enableProbeGi)) {
      hasMeshes = false;
      if (cpu.instances.empty() && !hasRibbons && !wantsGpu) return std::nullopt;
    }
  }

  auto resolveTexture = [&](std::uint32_t handle, const rhi::SampledTexture*& outTex,
                            const rhi::Sampler*& outSampler) {
    outTex = whiteTexture_.get();
    outSampler = linearSampler_.get();
    if (handle == 0U || !isValidTextureHandle(handle)) return;
    auto& slot = textureSlots_[handleIndex(handle)];
    if (!slot.gpuTexture && !slot.pendingPixels.empty()) {
      static_cast<void>(uploadPendingTexture(device, slot, "vfx_user_texture"));
    }
    if (slot.gpuTexture) {
      outTex = slot.gpuTexture.get();
      outSampler = slot.nearestFilter ? nearestSampler_.get() : linearSampler_.get();
    }
  };

  std::size_t uploadBytes = 0U;
  if (!cpu.instances.empty()) {
    const std::size_t instBytes = cpu.instances.size() * sizeof(renderer::VfxParticleInstance);
    std::memcpy(instanceBuffer_->mappedData(), cpu.instances.data(), instBytes);
    uploadBytes += instBytes;
  }
  if (hasRibbons) {
    const std::size_t vbBytes = cpu.ribbonVertices.size() * sizeof(renderer::VfxRibbonVertex);
    const std::size_t ibBytes = cpu.ribbonIndices.size() * sizeof(std::uint32_t);
    std::memcpy(ribbonVertexBuffer_->mappedData(), cpu.ribbonVertices.data(), vbBytes);
    std::memcpy(ribbonIndexBuffer_->mappedData(), cpu.ribbonIndices.data(), ibBytes);
    uploadBytes += vbBytes + ibBytes;
  }
  if (hasMeshes) {
    const std::size_t meshInstBytes = cpu.meshInstances.size() * sizeof(renderer::VfxMeshInstance);
    std::memcpy(meshInstanceBuffer_->mappedData(), cpu.meshInstances.data(), meshInstBytes);
    uploadBytes += meshInstBytes;
  }
  lastUploadedBytes_ = static_cast<std::uint32_t>(uploadBytes);

  auto pickGiPipe = [enableProbeGi](const std::vector<std::unique_ptr<rhi::Pipeline>>& giPipes,
                                    std::size_t slot) -> rhi::Pipeline* {
    return (enableProbeGi && slot < giPipes.size()) ? giPipes[slot].get() : nullptr;
  };
  auto fillBlendRefs = [&](const std::vector<PreparedVfxBlendEntry>& src,
                           std::vector<renderer::VfxBlendParticleRef>& dst,
                           std::unordered_map<std::uint32_t, std::size_t>& slotMap,
                           std::vector<std::unique_ptr<rhi::Pipeline>>& pipes,
                           const std::vector<std::unique_ptr<rhi::Pipeline>>& giPipes) {
    dst.clear();
    dst.reserve(src.size());
    for (const auto& b : src) {
      const rhi::SampledTexture* tex = nullptr;
      const rhi::Sampler* samp = nullptr;
      resolveTexture(b.textureHandle, tex, samp);
      const std::size_t slot = slotMap[b.textureHandle];
      dst.push_back(renderer::VfxBlendParticleRef{
          .sortDistanceSq = b.sortDistanceSq,
          .instanceIndex = b.instanceIndex,
          .renderMode = b.renderMode,
          .proceduralShape = b.proceduralShape,
          .pipeline = pipes[slot].get(),
          .giPipeline = pickGiPipe(giPipes, slot),
          .texture = tex,
          .sampler = samp,
          .lightingInfluence = b.lightingInfluence,
          .fogInfluence = b.fogInfluence,
      });
    }
  };
  auto fillAddBatches = [&](const std::vector<PreparedVfxAdditivePlan>& src,
                            std::vector<renderer::VfxAdditiveBatch>& dst,
                            std::unordered_map<std::uint32_t, std::size_t>& slotMap,
                            std::vector<std::unique_ptr<rhi::Pipeline>>& pipes,
                            const std::vector<std::unique_ptr<rhi::Pipeline>>& giPipes) {
    dst.clear();
    dst.reserve(src.size());
    for (const auto& a : src) {
      const rhi::SampledTexture* tex = nullptr;
      const rhi::Sampler* samp = nullptr;
      resolveTexture(a.textureHandle, tex, samp);
      const std::size_t slot = slotMap[a.textureHandle];
      dst.push_back(renderer::VfxAdditiveBatch{
          .firstInstance = a.firstInstance,
          .instanceCount = a.instanceCount,
          .renderMode = a.renderMode,
          .proceduralShape = a.proceduralShape,
          .pipeline = pipes[slot].get(),
          .giPipeline = pickGiPipe(giPipes, slot),
          .texture = tex,
          .sampler = samp,
          .lightingInfluence = a.lightingInfluence,
          .fogInfluence = a.fogInfluence,
      });
    }
  };
  auto fillRibbons = [&](const std::vector<PreparedVfxRibbonPlan>& src, std::vector<renderer::VfxRibbonBatch>& dst,
                         std::unordered_map<std::uint32_t, std::size_t>& slotMap,
                         std::vector<std::unique_ptr<rhi::Pipeline>>& pipes,
                         const std::vector<std::unique_ptr<rhi::Pipeline>>& giPipes) {
    dst.clear();
    dst.reserve(src.size());
    for (const auto& r : src) {
      const rhi::SampledTexture* tex = nullptr;
      const rhi::Sampler* samp = nullptr;
      resolveTexture(r.textureHandle, tex, samp);
      const std::size_t slot = slotMap[r.textureHandle];
      dst.push_back(renderer::VfxRibbonBatch{
          .sortDistanceSq = r.sortDistanceSq,
          .firstIndex = r.firstIndex,
          .indexCount = r.indexCount,
          .premultipliedAlpha = r.premultipliedAlpha,
          .pipeline = pipes[slot].get(),
          .giPipeline = pickGiPipe(giPipes, slot),
          .texture = tex,
          .sampler = samp,
          .lightingInfluence = r.lightingInfluence,
          .fogInfluence = r.fogInfluence,
      });
    }
  };

  fillBlendRefs(cpu.blendEntries, scratchBlendRefs_, blendPipeSlot, blendPipelines_, blendGiPipelines_);
  fillAddBatches(cpu.additiveBatches, scratchAdditiveBatches_, addPipeSlot, additivePipelines_, additiveGiPipelines_);
  if (needsSoftPass) {
    fillBlendRefs(cpu.softBlendEntries, scratchSoftBlendRefs_, softBlendPipeSlot, softBlendPipelines_,
                  softBlendGiPipelines_);
    fillAddBatches(cpu.softAdditiveBatches, scratchSoftAdditiveBatches_, softAddPipeSlot, softAdditivePipelines_,
                   softAdditiveGiPipelines_);
  } else {
    scratchSoftBlendRefs_.clear();
    scratchSoftAdditiveBatches_.clear();
  }
  if (hasRibbons) {
    fillRibbons(cpu.blendRibbonBatches, scratchBlendRibbonBatches_, ribBlendSlot, ribbonBlendPipelines_,
                ribbonBlendGiPipelines_);
    fillRibbons(cpu.additiveRibbonBatches, scratchAdditiveRibbonBatches_, ribAddSlot, ribbonAdditivePipelines_,
                ribbonAdditiveGiPipelines_);
    fillRibbons(cpu.softBlendRibbonBatches, scratchSoftBlendRibbonBatches_, ribSoftBlendSlot,
                ribbonSoftBlendPipelines_, ribbonSoftBlendGiPipelines_);
    fillRibbons(cpu.softAdditiveRibbonBatches, scratchSoftAdditiveRibbonBatches_, ribSoftAddSlot,
                ribbonSoftAdditivePipelines_, ribbonSoftAdditiveGiPipelines_);
  } else {
    scratchBlendRibbonBatches_.clear();
    scratchAdditiveRibbonBatches_.clear();
    scratchSoftBlendRibbonBatches_.clear();
    scratchSoftAdditiveRibbonBatches_.clear();
  }

  auto fillMeshes = [&](const std::vector<PreparedVfxMeshPlan>& src, std::vector<renderer::VfxMeshBatch>& dst,
                        std::unordered_map<std::uint32_t, std::size_t>& slotMap,
                        std::vector<std::unique_ptr<rhi::Pipeline>>& pipes,
                        const std::vector<std::unique_ptr<rhi::Pipeline>>& giPipes) {
    dst.clear();
    dst.reserve(src.size());
    for (const auto& m : src) {
      const ProceduralMeshGpu* geo = nullptr;
      if (m.customMeshAssetGuid != asset_system::AssetGuid{}) {
        geo = resolveCustomMeshGpu(device, m.customMeshAssetGuid);
      }
      if (geo == nullptr) {
        const auto fallbackShape =
            m.meshShape != asset_system::VfxMeshShape::None ? m.meshShape : asset_system::VfxMeshShape::Cube;
        const auto shapeIdx = static_cast<std::size_t>(fallbackShape);
        if (shapeIdx >= 1U && shapeIdx <= 4U) geo = &proceduralMeshes_[shapeIdx];
      }
      if (geo == nullptr || !geo->vertexBuffer || !geo->indexBuffer || geo->indexCount == 0U) continue;
      const rhi::SampledTexture* tex = nullptr;
      const rhi::Sampler* samp = nullptr;
      resolveTexture(m.textureHandle, tex, samp);
      const std::size_t slot = slotMap[m.textureHandle];
      dst.push_back(renderer::VfxMeshBatch{
          .firstInstance = m.firstInstance,
          .instanceCount = m.instanceCount,
          .indexCount = geo->indexCount,
          .premultipliedAlpha = m.premultipliedAlpha,
          .vertexBuffer = geo->vertexBuffer.get(),
          .indexBuffer = geo->indexBuffer.get(),
          .pipeline = pipes[slot].get(),
          .giPipeline = pickGiPipe(giPipes, slot),
          .texture = tex,
          .sampler = samp,
          .lightingInfluence = m.lightingInfluence,
          .fogInfluence = m.fogInfluence,
      });
    }
  };
  if (hasMeshes) {
    fillMeshes(cpu.blendMeshBatches, scratchBlendMeshBatches_, meshBlendSlot, meshBlendPipelines_,
               meshBlendGiPipelines_);
    fillMeshes(cpu.additiveMeshBatches, scratchAdditiveMeshBatches_, meshAddSlot, meshAdditivePipelines_,
               meshAdditiveGiPipelines_);
  } else {
    scratchBlendMeshBatches_.clear();
    scratchAdditiveMeshBatches_.clear();
  }

  auto countBlendRuns = [](const std::vector<renderer::VfxBlendParticleRef>& refs) -> std::uint32_t {
    if (refs.empty()) return 0U;
    std::uint32_t runs = 1U;
    for (std::size_t i = 1U; i < refs.size(); ++i) {
      const auto& prev = refs[i - 1U];
      const auto& cur = refs[i];
      if (prev.pipeline != cur.pipeline || prev.texture != cur.texture || prev.sampler != cur.sampler ||
          prev.renderMode != cur.renderMode || prev.proceduralShape != cur.proceduralShape ||
          prev.lightingInfluence != cur.lightingInfluence || prev.fogInfluence != cur.fogInfluence) {
        ++runs;
      }
    }
    return runs;
  };
  lastBlendRuns_ = countBlendRuns(scratchBlendRefs_) + countBlendRuns(scratchSoftBlendRefs_);
  lastAdditiveBatches_ = static_cast<std::uint32_t>(scratchAdditiveBatches_.size() + scratchSoftAdditiveBatches_.size());
  lastRibbonBatches_ = static_cast<std::uint32_t>(scratchBlendRibbonBatches_.size() +
                                                  scratchAdditiveRibbonBatches_.size() +
                                                  scratchSoftBlendRibbonBatches_.size() +
                                                  scratchSoftAdditiveRibbonBatches_.size());
  lastMeshBatches_ = static_cast<std::uint32_t>(scratchBlendMeshBatches_.size() + scratchAdditiveMeshBatches_.size());

  bool gpuActive = false;
  rhi::ResourceState gpuStateIn = rhi::ResourceState::Undefined;
  rhi::Buffer* migratedPrevStateBuffer = nullptr;
  rhi::ResourceState migratedPrevStateIncoming = rhi::ResourceState::Undefined;
  std::size_t migratedStateBytes = 0U;
  scratchGpuBatches_.clear();
  scratchGpuParams_.clear();
  if (wantsGpu) {
    // Spec 0302 R2 / ADR 0337 D2: bounded coalescing free-list GPU pool reconciliation.
    std::unordered_map<std::uint64_t, bool> aliveKeys;
    aliveKeys.reserve(snap.gpuEmitters.size());
    for (const auto& g : snap.gpuEmitters) {
      const std::uint64_t key = (g.instanceHandle << 8U) | (g.emitterIndex & 0xFFU);
      aliveKeys[key] = true;
    }
    gpuPool_.pruneDeadKeys(aliveKeys);
    const std::uint32_t survivingHighWater = gpuPool_.survivingStateHighWater();

    std::unordered_map<std::uint32_t, std::size_t> gpuBlendTexSlots;
    std::unordered_map<std::uint32_t, std::size_t> gpuAddTexSlots;
    std::size_t allocatedGpuEmitters = 0U;
    bool hitPoolCapThisFrame = false;
    for (const auto& g : snap.gpuEmitters) {
      if (g.emitter == nullptr) continue;
      const std::uint64_t key = (g.instanceHandle << 8U) | (g.emitterIndex & 0xFFU);
      const std::uint32_t cap = std::max<std::uint32_t>(1U, g.emitter->capacity);
      if (gpuPool_.acquireOrFind(key, g.programHandle, cap) == nullptr) {
        ++gpuPoolRejectedEmitters_;
        hitPoolCapThisFrame = true;
        gpuFallbackReason_ = VfxGpuFallbackReason::PoolCapacityExceeded;
        continue;
      }
      ++allocatedGpuEmitters;
      const std::uint32_t texH =
          (g.emitter->textureSlotIndex != 0U && isValidTextureHandle(g.emitter->textureSlotIndex))
              ? g.emitter->textureSlotIndex
              : 0U;
      if (g.emitter->blendMode == asset_system::VfxBlendMode::PremultipliedAlpha) {
        if (!gpuBlendTexSlots.contains(texH)) gpuBlendTexSlots.emplace(texH, gpuBlendTexSlots.size());
      } else {
        if (!gpuAddTexSlots.contains(texH)) gpuAddTexSlots.emplace(texH, gpuAddTexSlots.size());
      }
    }

    if (allocatedGpuEmitters > 0U) {
      bool buffersRecreated = false;
      if (ensureGpuComputeResources(device, renderExtent, allocatedGpuEmitters, gpuPool_.highWater(),
                                    gpuBlendTexSlots.size(), gpuAddTexSlots.size(), survivingHighWater,
                                    migratedPrevStateBuffer, migratedPrevStateIncoming, migratedStateBytes,
                                    buffersRecreated, externalTransientHdr == nullptr, enableProbeGi)) {
        if (buffersRecreated && migratedStateBytes == 0U) {
          gpuPool_.markAllForceReset();
        }
        if (!hitPoolCapThisFrame &&
            (gpuFallbackReason_ == VfxGpuFallbackReason::DepthNotSampleable ||
             gpuFallbackReason_ == VfxGpuFallbackReason::PoolCapacityExceeded)) {
          gpuFallbackReason_ = VfxGpuFallbackReason::None;
        }
        gpuStateIn = gpuStateIncoming_;
        gpuStateIncoming_ = rhi::ResourceState::ComputeShaderRead;

        scratchGpuParams_.reserve(allocatedGpuEmitters);
        scratchGpuBatches_.reserve(allocatedGpuEmitters);
        for (const auto& g : snap.gpuEmitters) {
          if (g.emitter == nullptr) continue;
          const auto& em = *g.emitter;
          const std::uint64_t key = (g.instanceHandle << 8U) | (g.emitterIndex & 0xFFU);
          auto* poolSlotPtr = gpuPool_.acquireOrFind(key, g.programHandle, std::max<std::uint32_t>(1U, em.capacity));
          if (poolSlotPtr == nullptr) continue;
          auto& poolSlot = *poolSlotPtr;
          const bool doReset = g.needsReset || poolSlot.forceReset;
          poolSlot.forceReset = false;

          const renderer::VfxGpuEmitterParams ep =
              packVfxGpuEmitterParams(g, poolSlot.slotCapacity, doReset, renderExtent, depthSampleable);

          const auto paramIdx = static_cast<std::uint32_t>(scratchGpuParams_.size());
          scratchGpuParams_.push_back(ep);

          const std::uint32_t texH =
              (em.textureSlotIndex != 0U && isValidTextureHandle(em.textureSlotIndex)) ? em.textureSlotIndex : 0U;
          const rhi::SampledTexture* tex = nullptr;
          const rhi::Sampler* samp = nullptr;
          resolveTexture(texH, tex, samp);
          const bool isPma = em.blendMode == asset_system::VfxBlendMode::PremultipliedAlpha;
          const std::size_t gpuSlot = isPma ? gpuBlendTexSlots[texH] : gpuAddTexSlots[texH];
          rhi::Pipeline* drawPipe = isPma ? gpuBlendPipelines_[gpuSlot].get()
                                          : gpuAdditivePipelines_[gpuSlot].get();
          rhi::Pipeline* drawGiPipe =
              isPma ? pickGiPipe(gpuBlendGiPipelines_, gpuSlot) : pickGiPipe(gpuAdditiveGiPipelines_, gpuSlot);
          scratchGpuBatches_.push_back(renderer::VfxGpuComputeBatch{
              .emitterParamIndex = paramIdx,
              .slotOffset = poolSlot.slotOffset,
              .slotCapacity = poolSlot.slotCapacity,
              .resetSlots = doReset,
              .renderMode = static_cast<std::uint32_t>(em.renderMode),
              .proceduralShape = static_cast<std::uint32_t>(em.proceduralShape),
              .premultipliedAlpha = isPma,
              .pipeline = drawPipe,
              .giPipeline = drawGiPipe,
              .texture = tex,
              .sampler = samp,
              .lightingInfluence = em.lightingInfluence,
              .fogInfluence = em.fogInfluence,
          });
        }

        if (!scratchGpuParams_.empty()) {
          const std::size_t paramBytes = scratchGpuParams_.size() * sizeof(renderer::VfxGpuEmitterParams);
          std::memcpy(gpuParamsBuffer_->mappedData(), scratchGpuParams_.data(), paramBytes);
          lastUploadedBytes_ += static_cast<std::uint32_t>(paramBytes);
          evaluator_.consumeGpuDispatchDeltas();
          gpuActive = true;
        }
      } else if (gpuInitFailed_) {
        // Spec 0302 R5: automatic immediate CPU fallback on shader/pipeline initialization failure.
        evaluator_.fallbackGpuEmittersToCpu();
        gpuPool_.clear();
        return prepareForFrame(device, cameraWorldPosition, primaryFrustumClip, renderExtent, depthSampleable,
                               externalTransientHdr, enableProbeGi);
      } else if (cpu.instances.empty() && !hasRibbons && !hasMeshes) {
        return std::nullopt;
      }
    } else if (cpu.instances.empty() && !hasRibbons && !hasMeshes) {
      return std::nullopt;
    }
  }

  return renderer::VfxRenderInput{
      .blendPipeline = *blendPipelines_[0],
      .additivePipeline = *additivePipelines_[0],
      .defaultWhiteTexture = *whiteTexture_,
      .defaultSampler = *linearSampler_,
      .quadVertexBuffer = *quadVertexBuffer_,
      .quadIndexBuffer = *quadIndexBuffer_,
      .instanceBuffer = *instanceBuffer_,
      .blendParticles = scratchBlendRefs_,
      .additiveBatches = scratchAdditiveBatches_,
      .ribbonVertexBuffer = hasRibbons ? ribbonVertexBuffer_.get() : nullptr,
      .ribbonIndexBuffer = hasRibbons ? ribbonIndexBuffer_.get() : nullptr,
      .blendRibbonBatches = scratchBlendRibbonBatches_,
      .additiveRibbonBatches = scratchAdditiveRibbonBatches_,
      .meshInstanceBuffer = hasMeshes ? meshInstanceBuffer_.get() : nullptr,
      .blendMeshBatches = scratchBlendMeshBatches_,
      .additiveMeshBatches = scratchAdditiveMeshBatches_,
      .softHdrTarget = needsSoftPass ? (externalTransientHdr ? externalTransientHdr : softHdrTarget_.get()) : nullptr,
      .softCopyPipeline = needsSoftPass ? softCopyPipeline_.get() : nullptr,
      .depthSampler = (needsSoftPass || gpuActive) ? nearestSampler_.get() : nullptr,
      .softBlendPipeline = needsSoftPass ? softBlendPipelines_[0].get() : nullptr,
      .softAdditivePipeline = needsSoftPass ? softAdditivePipelines_[0].get() : nullptr,
      .softBlendParticles = scratchSoftBlendRefs_,
      .softAdditiveBatches = scratchSoftAdditiveBatches_,
      .softBlendRibbonBatches = scratchSoftBlendRibbonBatches_,
      .softAdditiveRibbonBatches = scratchSoftAdditiveRibbonBatches_,
      .gpuSimPipeline = gpuActive ? gpuSimPipeline_.get() : nullptr,
      .gpuParamsBuffer = gpuActive ? gpuParamsBuffer_.get() : nullptr,
      .gpuStateBuffer = gpuActive ? gpuStateBuffer_.get() : nullptr,
      .gpuInstanceBuffer = gpuActive ? gpuInstanceBuffer_.get() : nullptr,
      .gpuIndirectBuffer = gpuActive ? gpuIndirectBuffer_.get() : nullptr,
      .gpuIndirectInitBuffer = gpuActive ? gpuIndirectInitBuffer_.get() : nullptr,
      .gpuIndirectResetBytes =
          gpuActive ? scratchGpuParams_.size() * sizeof(renderer::VfxDrawIndexedIndirectCommand) : 0U,
      .gpuStateIncoming = gpuStateIn,
      .gpuPrevStateBuffer = gpuActive ? migratedPrevStateBuffer : nullptr,
      .gpuPrevStateIncoming = gpuActive ? migratedPrevStateIncoming : rhi::ResourceState::Undefined,
      .gpuStateMigrateBytes = gpuActive ? migratedStateBytes : 0U,
      .gpuHdrTarget = gpuActive ? (externalTransientHdr ? externalTransientHdr : gpuHdrTarget_.get()) : nullptr,
      .gpuCopyPipeline = gpuActive ? gpuCopyPipeline_.get() : nullptr,
      .gpuBlendPipeline = gpuActive ? gpuBlendPipelines_[0].get() : nullptr,
      .gpuAdditivePipeline = gpuActive ? gpuAdditivePipelines_[0].get() : nullptr,
      .gpuBatches = scratchGpuBatches_,
      .blendGiPipeline = pickGiPipe(blendGiPipelines_, 0U),
      .additiveGiPipeline = pickGiPipe(additiveGiPipelines_, 0U),
      .softBlendGiPipeline = needsSoftPass ? pickGiPipe(softBlendGiPipelines_, 0U) : nullptr,
      .softAdditiveGiPipeline = needsSoftPass ? pickGiPipe(softAdditiveGiPipelines_, 0U) : nullptr,
      .gpuBlendGiPipeline = gpuActive ? pickGiPipe(gpuBlendGiPipelines_, 0U) : nullptr,
      .gpuAdditiveGiPipeline = gpuActive ? pickGiPipe(gpuAdditiveGiPipelines_, 0U) : nullptr,
  };
}

void VfxHost::releaseGpuResources(rhi::Device* device) noexcept {
  if (device != nullptr) {
    static_cast<void>(device->waitIdle());
  }
  blendPipelines_.clear();
  additivePipelines_.clear();
  softBlendPipelines_.clear();
  softAdditivePipelines_.clear();
  ribbonBlendPipelines_.clear();
  ribbonAdditivePipelines_.clear();
  ribbonSoftBlendPipelines_.clear();
  ribbonSoftAdditivePipelines_.clear();
  meshBlendPipelines_.clear();
  meshAdditivePipelines_.clear();
  blendGiPipelines_.clear();
  additiveGiPipelines_.clear();
  softBlendGiPipelines_.clear();
  softAdditiveGiPipelines_.clear();
  ribbonBlendGiPipelines_.clear();
  ribbonAdditiveGiPipelines_.clear();
  ribbonSoftBlendGiPipelines_.clear();
  ribbonSoftAdditiveGiPipelines_.clear();
  meshBlendGiPipelines_.clear();
  meshAdditiveGiPipelines_.clear();
  gpuBlendPipelines_.clear();
  gpuAdditivePipelines_.clear();
  gpuBlendGiPipelines_.clear();
  gpuAdditiveGiPipelines_.clear();
  gpuCopyPipeline_.reset();
  gpuHdrTarget_.reset();
  gpuTargetExtent_ = {0U, 0U};
  gpuSimPipeline_.reset();
  gpuParamsBuffer_.reset();
  gpuStateBuffer_.reset();
  retiredGpuStateBuffer_.reset();
  gpuInstanceBuffer_.reset();
  gpuIndirectBuffer_.reset();
  gpuIndirectInitBuffer_.reset();
  gpuIndirectCapacity_ = 0U;
  gpuPoolCapacity_ = 0U;
  gpuPoolReallocCount_ = 0U;
  gpuPoolRejectedEmitters_ = 0U;
  gpuStateIncoming_ = rhi::ResourceState::Undefined;
  gpuPool_.clear();
  softCopyPipeline_.reset();
  softHdrTarget_.reset();
  softTargetExtent_ = {0U, 0U};
  meshInstanceBuffer_.reset();
  customMeshes_.clear();
  for (auto& pm : proceduralMeshes_) {
    pm.indexBuffer.reset();
    pm.vertexBuffer.reset();
    pm.indexCount = 0U;
  }
  ribbonIndexBuffer_.reset();
  ribbonVertexBuffer_.reset();
  instanceBuffer_.reset();
  quadIndexBuffer_.reset();
  quadVertexBuffer_.reset();
  nearestSampler_.reset();
  linearSampler_.reset();
  whiteTexture_.reset();
  retiredTextures_.clear();
  for (auto& slot : textureSlots_) {
    slot.gpuTexture.reset();
  }
  vertexSpirv_.clear();
  fragmentSpirv_.clear();
  softVertexSpirv_.clear();
  softFragmentSpirv_.clear();
  ribbonVertexSpirv_.clear();
  ribbonFragmentSpirv_.clear();
  ribbonSoftVertexSpirv_.clear();
  ribbonSoftFragmentSpirv_.clear();
  copyVertexSpirv_.clear();
  copyFragmentSpirv_.clear();
  meshVertexSpirv_.clear();
  meshFragmentSpirv_.clear();
  gpuSimComputeSpirv_.clear();
  gpuParticleVertexSpirv_.clear();
  gpuParticleFragmentSpirv_.clear();
  particleGiFragmentSpirv_.clear();
  softGiFragmentSpirv_.clear();
  ribbonGiFragmentSpirv_.clear();
  ribbonSoftGiFragmentSpirv_.clear();
  meshGiFragmentSpirv_.clear();
  gpuParticleGiFragmentSpirv_.clear();
  initFailed_ = false;
  softInitFailed_ = false;
  ribbonInitFailed_ = false;
  meshInitFailed_ = false;
  gpuInitFailed_ = false;
}

[[nodiscard]] renderer::VfxMeshInstance packMeshInstance(const VfxSnapshotParticle& p) noexcept {
  renderer::VfxMeshInstance inst{};
  inst.posScale = {p.center[0], p.center[1], p.center[2], p.width};
  inst.quatRot = p.orientation;
  inst.rgbAlpha = {p.rgb[0], p.rgb[1], p.rgb[2], p.alpha};
  inst.meshScaleRim = {p.meshScale[0], p.meshScale[1], p.meshScale[2], 0.45f};
  inst.uvRect = p.uvRect;
  return inst;
}

void buildProceduralMeshGeometry(asset_system::VfxMeshShape shape, std::vector<renderer::VfxMeshVertex>& verts,
                                 std::vector<std::uint16_t>& indices) {
  verts.clear();
  indices.clear();

  auto addOutwardFacet = [&](const std::array<float, 3>& a, const std::array<float, 3>& b,
                             const std::array<float, 3>& c, const std::array<float, 2>& uvA,
                             const std::array<float, 2>& uvB, const std::array<float, 2>& uvC) {
    const std::array<float, 3> ab{b[0] - a[0], b[1] - a[1], b[2] - a[2]};
    const std::array<float, 3> ac{c[0] - a[0], c[1] - a[1], c[2] - a[2]};
    std::array<float, 3> n = cross3(ab, ac);
    if (!normalize3(n)) n = {0.0f, 1.0f, 0.0f};
    const std::array<float, 3> mid{(a[0] + b[0] + c[0]) / 3.0f, (a[1] + b[1] + c[1]) / 3.0f,
                                   (a[2] + b[2] + c[2]) / 3.0f};
    const float dotOut = n[0] * mid[0] + n[1] * mid[1] + n[2] * mid[2];
    const auto base = static_cast<std::uint16_t>(verts.size());
    if (dotOut >= 0.0f) {
      verts.push_back({a, n, uvA});
      verts.push_back({b, n, uvB});
      verts.push_back({c, n, uvC});
    } else {
      n = {-n[0], -n[1], -n[2]};
      verts.push_back({a, n, uvA});
      verts.push_back({c, n, uvC});
      verts.push_back({b, n, uvB});
    }
    indices.push_back(base);
    indices.push_back(static_cast<std::uint16_t>(base + 1U));
    indices.push_back(static_cast<std::uint16_t>(base + 2U));
  };

  if (shape == asset_system::VfxMeshShape::Cube) {
    struct Face {
      std::array<float, 3> p[4];
      std::array<float, 3> n;
    };
    const Face faces[6] = {
        {{{-0.5f, -0.5f, 0.5f}, {0.5f, -0.5f, 0.5f}, {0.5f, 0.5f, 0.5f}, {-0.5f, 0.5f, 0.5f}}, {0.0f, 0.0f, 1.0f}},
        {{{0.5f, -0.5f, -0.5f}, {-0.5f, -0.5f, -0.5f}, {-0.5f, 0.5f, -0.5f}, {0.5f, 0.5f, -0.5f}}, {0.0f, 0.0f, -1.0f}},
        {{{0.5f, -0.5f, 0.5f}, {0.5f, -0.5f, -0.5f}, {0.5f, 0.5f, -0.5f}, {0.5f, 0.5f, 0.5f}}, {1.0f, 0.0f, 0.0f}},
        {{{-0.5f, -0.5f, -0.5f}, {-0.5f, -0.5f, 0.5f}, {-0.5f, 0.5f, 0.5f}, {-0.5f, 0.5f, -0.5f}}, {-1.0f, 0.0f, 0.0f}},
        {{{-0.5f, 0.5f, 0.5f}, {0.5f, 0.5f, 0.5f}, {0.5f, 0.5f, -0.5f}, {-0.5f, 0.5f, -0.5f}}, {0.0f, 1.0f, 0.0f}},
        {{{-0.5f, -0.5f, -0.5f}, {0.5f, -0.5f, -0.5f}, {0.5f, -0.5f, 0.5f}, {-0.5f, -0.5f, 0.5f}}, {0.0f, -1.0f, 0.0f}},
    };
    const std::array<float, 2> uvs[4] = {{0.0f, 1.0f}, {1.0f, 1.0f}, {1.0f, 0.0f}, {0.0f, 0.0f}};
    for (const auto& f : faces) {
      const auto base = static_cast<std::uint16_t>(verts.size());
      for (int i = 0; i < 4; ++i) verts.push_back({f.p[i], f.n, uvs[i]});
      indices.push_back(base);
      indices.push_back(static_cast<std::uint16_t>(base + 1U));
      indices.push_back(static_cast<std::uint16_t>(base + 2U));
      indices.push_back(base);
      indices.push_back(static_cast<std::uint16_t>(base + 2U));
      indices.push_back(static_cast<std::uint16_t>(base + 3U));
    }
    return;
  }

  if (shape == asset_system::VfxMeshShape::Octahedron) {
    const std::array<float, 3> top{0.0f, 0.65f, 0.0f};
    const std::array<float, 3> bot{0.0f, -0.65f, 0.0f};
    const std::array<float, 3> ring[4] = {
        {0.5f, 0.0f, 0.0f},
        {0.0f, 0.0f, -0.5f},
        {-0.5f, 0.0f, 0.0f},
        {0.0f, 0.0f, 0.5f},
    };
    for (int i = 0; i < 4; ++i) {
      const auto& p0 = ring[i];
      const auto& p1 = ring[(i + 1) % 4];
      addOutwardFacet(top, p0, p1, {0.5f, 0.0f}, {0.0f, 1.0f}, {1.0f, 1.0f});
      addOutwardFacet(bot, p1, p0, {0.5f, 1.0f}, {1.0f, 0.0f}, {0.0f, 0.0f});
    }
    return;
  }

  if (shape == asset_system::VfxMeshShape::Shard) {
    const std::array<float, 3> top{0.05f, 0.72f, -0.04f};
    const std::array<float, 3> bot{-0.04f, -0.58f, 0.05f};
    const float radii[6] = {0.48f, 0.34f, 0.52f, 0.36f, 0.46f, 0.32f};
    const float yOff[6] = {0.06f, -0.05f, 0.08f, -0.04f, 0.03f, -0.07f};
    std::array<float, 3> ring[6]{};
    constexpr float kTwoPi = 6.28318530718f;
    for (int i = 0; i < 6; ++i) {
      const float a = static_cast<float>(i) * (kTwoPi / 6.0f);
      ring[i] = {std::cos(a) * radii[i], yOff[i], std::sin(a) * radii[i]};
    }
    for (int i = 0; i < 6; ++i) {
      const auto& p0 = ring[i];
      const auto& p1 = ring[(i + 1) % 6];
      addOutwardFacet(top, p0, p1, {0.5f, 0.0f}, {0.0f, 1.0f}, {1.0f, 1.0f});
      addOutwardFacet(bot, p1, p0, {0.5f, 1.0f}, {1.0f, 0.0f}, {0.0f, 0.0f});
    }
    return;
  }

  // VfxMeshShape::Ring (24x8 torus lying in XZ plane).
  constexpr int kMajorSegs = 24;
  constexpr int kMinorSegs = 8;
  constexpr float kMajorR = 0.50f;
  constexpr float kMinorR = 0.10f;
  constexpr float kTwoPi = 6.28318530718f;
  for (int i = 0; i <= kMajorSegs; ++i) {
    const float uFrac = static_cast<float>(i) / static_cast<float>(kMajorSegs);
    const float u = uFrac * kTwoPi;
    const float cu = std::cos(u);
    const float su = std::sin(u);
    for (int j = 0; j <= kMinorSegs; ++j) {
      const float vFrac = static_cast<float>(j) / static_cast<float>(kMinorSegs);
      const float v = vFrac * kTwoPi;
      const float cv = std::cos(v);
      const float sv = std::sin(v);
      const std::array<float, 3> n{cu * cv, sv, su * cv};
      const std::array<float, 3> pos{cu * (kMajorR + kMinorR * cv), kMinorR * sv, su * (kMajorR + kMinorR * cv)};
      verts.push_back({pos, n, {uFrac, vFrac}});
    }
  }
  const int stride = kMinorSegs + 1;
  for (int i = 0; i < kMajorSegs; ++i) {
    for (int j = 0; j < kMinorSegs; ++j) {
      const auto i00 = static_cast<std::uint16_t>(i * stride + j);
      const auto i01 = static_cast<std::uint16_t>(i * stride + (j + 1));
      const auto i10 = static_cast<std::uint16_t>((i + 1) * stride + j);
      const auto i11 = static_cast<std::uint16_t>((i + 1) * stride + (j + 1));
      indices.push_back(i00);
      indices.push_back(i01);
      indices.push_back(i11);
      indices.push_back(i00);
      indices.push_back(i11);
      indices.push_back(i10);
    }
  }
}

}  // namespace atlantis::runtime

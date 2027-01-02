#include <atlantis/profile.h>
#include <atlantis/renderer/bloom.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/diffuse_gi.h>

#include "deferred_frame_detail.h"

#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <numeric>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include <atlantis/assert.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/renderer/draw_order.h>
#include <atlantis/renderer/frustum_culling.h>

#include "exposure.h"
#include "pbr_anisotropic_push_constants.h"
#include "pbr_clearcoat_push_constants.h"
#include "pbr_push_constants.h"
#include "pbr_sheen_push_constants.h"
#include "pbr_terrain_splat_push_constants.h"

namespace atlantis::renderer {

static bool intersectsPointLightRange(const MeshLocalBounds& bounds, const std::array<float, 16>& world,
                                      const std::array<float, 3>& position, float range) {
  const auto& [minimum, maximum] = bounds;
  float distanceSquared = 0.0f;
  for (std::size_t axis = 0; axis < 3; ++axis) {
    float low = world[12 + axis];
    float high = low;
    for (std::size_t i = 0; i < 3; ++i) {
      const float a = world[i * 4 + axis] * minimum[i];
      const float b = world[i * 4 + axis] * maximum[i];
      low += std::min(a, b);
      high += std::max(a, b);
    }
    const float distance = std::max({low - position[axis], position[axis] - high, 0.0f});
    distanceSquared += distance * distance;
  }
  const float guardedRange = range + 0.0001f;
  return !(distanceSquared > guardedRange * guardedRange);
}

bool intersectsPointLightRange(const DrawItem& item, const std::array<float, 3>& position, float range) {
  const auto& bounds = item.mesh->localBounds();
  return !bounds || intersectsPointLightRange(*bounds, item.objectToWorld, position, range);
}

namespace {

using ShadowMatrix = std::array<float, 16>;
using ShadowVector = std::array<float, 3>;

struct ShadowFace {
  ShadowVector right;
  ShadowVector down;
  ShadowVector forward;
};

// Keep orientation and order in sync with shaders/common/local_shadow.slang.
constexpr std::array<ShadowFace, 6> kShadowFaces{{
    {{0, 0, -1}, {0, -1, 0}, {1, 0, 0}}, {{0, 0, 1}, {0, -1, 0}, {-1, 0, 0}},
    {{1, 0, 0}, {0, 0, 1}, {0, 1, 0}}, {{1, 0, 0}, {0, 0, -1}, {0, -1, 0}},
    {{1, 0, 0}, {0, -1, 0}, {0, 0, 1}}, {{-1, 0, 0}, {0, -1, 0}, {0, 0, -1}},
}};

ShadowMatrix shadowFaceMatrix(const ShadowFace& face, const ShadowVector& light, float range) {
  constexpr float kGuardScale = (kLocalShadowTileSize - 4.0f) / kLocalShadowTileSize;
  const float nearPlane = std::min(0.02f, range / 64.0f);
  const float depthScale = range / (range - nearPlane);
  ShadowMatrix result{};
  const auto writeRow = [&](std::size_t row, const ShadowVector& axis, float scale, float offset) {
    for (std::size_t i = 0; i < 3; ++i) result[i * 4 + row] = axis[i] * scale;
    result[12 + row] = offset - scale * std::inner_product(axis.begin(), axis.end(), light.begin(), 0.0f);
  };
  writeRow(0, face.right, kGuardScale, 0.0f);
  writeRow(1, face.down, kGuardScale, 0.0f);
  writeRow(2, face.forward, depthScale, -nearPlane * depthScale);
  writeRow(3, face.forward, 1.0f, 0.0f);
  return result;
}

ShadowMatrix multiplyShadowMatrix(const ShadowMatrix& a, const ShadowMatrix& b) {
  ShadowMatrix result{};
  for (std::size_t column = 0; column < 4; ++column) {
    for (std::size_t row = 0; row < 4; ++row) {
      for (std::size_t i = 0; i < 4; ++i) result[column * 4 + row] += a[i * 4 + row] * b[column * 4 + i];
    }
  }
  return result;
}

bool canIntersectFace(const MeshLocalBounds& bounds, const ShadowMatrix& clip) {
  return overlapsClipBox(clip, bounds);
}

[[nodiscard]] bool isBlended(const DrawItem& item) {
  return isTransparentAlphaMode(item.material->alphaMode());
}

// Contiguous open-addressing rank/count map eliminating per-frame unordered_map heap nodes (Spec 0390 R3).
template <class Key, class Hash = std::hash<Key>>
class FlatRankTable {
 public:
  explicit FlatRankTable(std::size_t expectedUnique = 16U) {
    std::size_t cap = 32U;
    while (cap < expectedUnique * 2U) cap <<= 1U;
    slots_.resize(cap);
  }

  [[nodiscard]] std::uint32_t firstSeenRank(const Key& key) {
    if ((size_ + 1U) * 10U >= slots_.size() * 7U) rehash(slots_.size() << 1U);
    const std::size_t mask = slots_.size() - 1U;
    std::size_t idx = Hash{}(key) & mask;
    while (slots_[idx].occupied) {
      if (slots_[idx].key == key) return slots_[idx].value;
      idx = (idx + 1U) & mask;
    }
    const auto rank = static_cast<std::uint32_t>(size_++);
    slots_[idx] = Slot{key, rank, true};
    return rank;
  }

  std::uint32_t increment(const Key& key) {
    if ((size_ + 1U) * 10U >= slots_.size() * 7U) rehash(slots_.size() << 1U);
    const std::size_t mask = slots_.size() - 1U;
    std::size_t idx = Hash{}(key) & mask;
    while (slots_[idx].occupied) {
      if (slots_[idx].key == key) return ++slots_[idx].value;
      idx = (idx + 1U) & mask;
    }
    ++size_;
    slots_[idx] = Slot{key, 1U, true};
    return 1U;
  }

  [[nodiscard]] std::uint32_t countOf(const Key& key) const noexcept {
    const std::size_t mask = slots_.size() - 1U;
    std::size_t idx = Hash{}(key) & mask;
    while (slots_[idx].occupied) {
      if (slots_[idx].key == key) return slots_[idx].value;
      idx = (idx + 1U) & mask;
    }
    return 0U;
  }

 private:
  struct Slot {
    Key key{};
    std::uint32_t value = 0U;
    bool occupied = false;
  };

  void rehash(std::size_t newCap) {
    std::vector<Slot> next(newCap);
    const std::size_t mask = newCap - 1U;
    for (const auto& s : slots_) {
      if (!s.occupied) continue;
      std::size_t idx = Hash{}(s.key) & mask;
      while (next[idx].occupied) idx = (idx + 1U) & mask;
      next[idx] = s;
    }
    slots_ = std::move(next);
  }

  std::vector<Slot> slots_;
  std::size_t size_ = 0U;
};

[[nodiscard]] std::uint32_t floatBits(float v) noexcept {
  std::uint32_t bits = 0U;
  std::memcpy(&bits, &v, sizeof(bits));
  return bits;
}

[[nodiscard]] std::size_t hashCombine(std::size_t seed, std::size_t v) noexcept {
  return seed ^ (v + 0x9e3779b97f4a7c15ULL + (seed << 6) + (seed >> 2));
}

constexpr std::uint32_t kMinInstancedBatchSize = 2;
constexpr std::size_t kInstanceMatrixBytes = sizeof(float) * 16;

struct MaskShadowPushConstants {
  std::array<float, 16> objectToClip{};
  float alphaCutoff = 0.0f;
  float baseColorAlpha = 1.0f;
  float padding[2] = {};
};
static_assert(sizeof(MaskShadowPushConstants) == 80);

// Spec 0289 / ADR 0326 D3: 112-byte instanced CSM shadow push constants matching shaders/instanced/instanced_shadow.slang.
struct InstancedCascadeOpaquePushConstants {
  std::array<float, 16> viewProjection{};
  std::array<float, 4> windDirStrengthTime{1.0f, 0.0f, 0.0f, 0.0f};
  std::array<float, 4> windParamsEffective{1.0f, 0.25f, 0.15f, 1.0f};
  float windAmplitude = 0.0f;
  float windHeightAnchor = 0.0f;
  float windPad[2] = {};
};
static_assert(sizeof(InstancedCascadeOpaquePushConstants) == 112);

struct InstancedCascadeMaskPushConstants {
  std::array<float, 16> viewProjection{};
  float alphaCutoff = 0.0f;
  float baseColorAlpha = 1.0f;
  float windAmplitude = 0.0f;
  float windHeightAnchor = 0.0f;
  std::array<float, 4> windDirStrengthTime{1.0f, 0.0f, 0.0f, 0.0f};
  std::array<float, 4> windParamsEffective{1.0f, 0.25f, 0.15f, 1.0f};
};
static_assert(sizeof(InstancedCascadeMaskPushConstants) == 112);

[[nodiscard]] bool sameWindProfile(const DrawItem& a, const DrawItem& b) noexcept {
  return a.windAmplitude == b.windAmplitude && a.windHeightAnchor == b.windHeightAnchor &&
         a.windFrequency == b.windFrequency;
}

struct CascadeCasterBatch {
  std::vector<std::uint32_t> opaqueOrder;
  std::vector<std::uint32_t> maskOrder;
};

struct MeshSkinKey {
  const Mesh* mesh = nullptr;
  const rhi::Buffer* skin = nullptr;
  friend bool operator==(const MeshSkinKey&, const MeshSkinKey&) = default;
};

struct MeshSkinKeyHash {
  std::size_t operator()(const MeshSkinKey& k) const noexcept {
    const auto h1 = std::hash<const void*>{}(k.mesh);
    const auto h2 = std::hash<const void*>{}(k.skin);
    return h1 ^ (h2 + 0x9e3779b97f4a7c15ULL + (h1 << 6) + (h1 >> 2));
  }
};

struct CascadeOpaqueRunKey {
  const Mesh* mesh = nullptr;
  std::uint32_t windAmp = 0U;
  std::uint32_t windAnchor = 0U;
  std::uint32_t windFreq = 0U;
  friend bool operator==(const CascadeOpaqueRunKey&, const CascadeOpaqueRunKey&) = default;
};

struct CascadeOpaqueRunKeyHash {
  std::size_t operator()(const CascadeOpaqueRunKey& k) const noexcept {
    std::size_t h = std::hash<const void*>{}(k.mesh);
    h = hashCombine(h, k.windAmp);
    h = hashCombine(h, k.windAnchor);
    return hashCombine(h, k.windFreq);
  }
};

struct CascadeMaskRunKey {
  const rhi::Pipeline* pipeline = nullptr;
  const Mesh* mesh = nullptr;
  std::uint32_t cutoff = 0U;
  std::uint32_t baseAlpha = 0U;
  std::uint32_t windAmp = 0U;
  std::uint32_t windAnchor = 0U;
  std::uint32_t windFreq = 0U;
  friend bool operator==(const CascadeMaskRunKey&, const CascadeMaskRunKey&) = default;
};

struct CascadeMaskRunKeyHash {
  std::size_t operator()(const CascadeMaskRunKey& k) const noexcept {
    std::size_t h = std::hash<const void*>{}(k.pipeline);
    h = hashCombine(h, std::hash<const void*>{}(k.mesh));
    h = hashCombine(h, k.cutoff);
    h = hashCombine(h, k.baseAlpha);
    h = hashCombine(h, k.windAmp);
    h = hashCombine(h, k.windAnchor);
    return hashCombine(h, k.windFreq);
  }
};

[[nodiscard]] std::array<CascadeCasterBatch, 4> buildDirectionalCascadeBatches(
    const DirectionalShadowCascadeInput& cascades, std::span<const DrawItem> items,
    std::span<const std::uint8_t> lodCulledMask, const InstancingInput* instancing, const SkinningInput* skinning,
    bool windActive, FrameDrawStats& stats) {
  std::array<CascadeCasterBatch, 4> batches{};
  const bool canInstOpaque = instancing && instancing->cascadeOpaquePipeline && instancing->instanceBuffer &&
                             instancing->instanceBuffer->mappedData();
  const bool canInstMask = instancing && !instancing->cascadeMaskPipelinesByDrawItem.empty() &&
                           instancing->instanceBuffer && instancing->instanceBuffer->mappedData();
  const bool canSkinOpaque = skinning && skinning->cascadeOpaquePipeline && skinning->jointPaletteBuffer &&
                             skinning->instanceBuffer && skinning->instanceBuffer->mappedData();
  const bool canSkinMask = skinning && !skinning->cascadeMaskPipelinesByDrawItem.empty() &&
                           skinning->jointPaletteBuffer && skinning->instanceBuffer &&
                           skinning->instanceBuffer->mappedData();

  for (std::uint32_t c = 0; c < 4; ++c) {
    auto& batch = batches[c];
    const auto& clip = cascades.cascadeViewProjections[c];
    std::vector<ShadowCasterSortInput> opaqueSort(items.size());
    std::vector<std::uint32_t> opaqueIndices;
    opaqueIndices.reserve(items.size());
    std::vector<std::uint32_t> maskIndices;
    FlatRankTable<CascadeOpaqueRunKey, CascadeOpaqueRunKeyHash> opaqueInstCounts(16U);
    FlatRankTable<CascadeMaskRunKey, CascadeMaskRunKeyHash> maskInstCounts(8U);

    for (std::size_t i = 0; i < items.size(); ++i) {
      const DrawItem& item = items[i];
      if (isBlended(item)) {
        opaqueSort[i].visible = false;
        continue;
      }
      if (!lodCulledMask.empty() && lodCulledMask[i] != 0U) {
        opaqueSort[i].visible = false;
        ++stats.shadowCasterCulled;
        continue;
      }
      if (!overlapsViewFrustum(clip, item)) {
        opaqueSort[i].visible = false;
        ++stats.shadowCasterCulled;
        continue;
      }
      if (item.material->alphaMode() == MaterialAlphaMode::Mask) {
        opaqueSort[i].visible = false;
        if (i < cascades.maskPipelinesByDrawItem.size() && cascades.maskPipelinesByDrawItem[i] != nullptr &&
            item.material->sampledTexture() != nullptr && item.material->sampler() != nullptr) {
          ++stats.shadowCasterDrawn;
          maskIndices.push_back(static_cast<std::uint32_t>(i));
          if (canInstMask && item.skinBuffer == nullptr && i < instancing->cascadeMaskPipelinesByDrawItem.size() &&
              instancing->cascadeMaskPipelinesByDrawItem[i] != nullptr) {
            maskInstCounts.increment(CascadeMaskRunKey{
                instancing->cascadeMaskPipelinesByDrawItem[i], item.mesh, floatBits(item.material->alphaCutoff()),
                floatBits(item.material->baseColorFactor()[3]), floatBits(item.windAmplitude),
                floatBits(item.windHeightAnchor), floatBits(item.windFrequency)});
          }
        } else if (item.material->baseColorFactor()[3] >= item.material->alphaCutoff()) {
          opaqueSort[i].visible = true;
          ++stats.shadowCasterDrawn;
          opaqueIndices.push_back(static_cast<std::uint32_t>(i));
          if (canInstOpaque && item.skinBuffer == nullptr) {
            opaqueInstCounts.increment(CascadeOpaqueRunKey{item.mesh, floatBits(item.windAmplitude),
                                                           floatBits(item.windHeightAnchor),
                                                           floatBits(item.windFrequency)});
          }
        }
        continue;
      }
      ++stats.shadowCasterDrawn;
      opaqueIndices.push_back(static_cast<std::uint32_t>(i));
      if (canInstOpaque && item.skinBuffer == nullptr) {
        opaqueInstCounts.increment(CascadeOpaqueRunKey{item.mesh, floatBits(item.windAmplitude),
                                                       floatBits(item.windHeightAnchor),
                                                       floatBits(item.windFrequency)});
      }
    }

    // Group opaque cascade casters by actual bound shadow pipeline before mesh (Spec 0390 R2 / ADR 0415 D2).
    FlatRankTable<const rhi::Pipeline*> opaquePipelineRanks(4U);
    FlatRankTable<MeshSkinKey, MeshSkinKeyHash> opaqueMeshRanks(16U);
    for (const std::uint32_t i : opaqueIndices) {
      const DrawItem& item = items[i];
      const rhi::Pipeline* effectivePipe = &cascades.opaquePipeline;
      if (canSkinOpaque && item.skinBuffer != nullptr) {
        effectivePipe = skinning->cascadeOpaquePipeline;
      } else if (canInstOpaque && item.skinBuffer == nullptr) {
        const std::uint32_t minBatch = (windActive && item.windAmplitude > 0.0f) ? 1U : kMinInstancedBatchSize;
        const std::uint32_t cnt = opaqueInstCounts.countOf(CascadeOpaqueRunKey{
            item.mesh, floatBits(item.windAmplitude), floatBits(item.windHeightAnchor), floatBits(item.windFrequency)});
        if (cnt >= minBatch) effectivePipe = instancing->cascadeOpaquePipeline;
      }
      opaqueSort[i].pipelineRank = opaquePipelineRanks.firstSeenRank(effectivePipe);
      opaqueSort[i].meshRank = opaqueMeshRanks.firstSeenRank(MeshSkinKey{item.mesh, item.skinBuffer});
    }
    batch.opaqueOrder = computeShadowCasterOrder(opaqueSort);

    if (maskIndices.size() > 1U) {
      // Deterministic first-seen effective mask pipeline + mesh sort (ASLR-independent, Spec 0390 R2).
      FlatRankTable<const rhi::Pipeline*> maskPipeRanks(8U);
      FlatRankTable<MeshSkinKey, MeshSkinKeyHash> maskMeshRanks(8U);
      std::vector<std::uint32_t> maskPipeRankBySlot(items.size(), 0U);
      std::vector<std::uint32_t> maskMeshRankBySlot(items.size(), 0U);
      for (const std::uint32_t i : maskIndices) {
        const DrawItem& item = items[i];
        const rhi::Pipeline* effectivePipe = cascades.maskPipelinesByDrawItem[i];
        if (canSkinMask && item.skinBuffer != nullptr && i < skinning->cascadeMaskPipelinesByDrawItem.size() &&
            skinning->cascadeMaskPipelinesByDrawItem[i] != nullptr) {
          effectivePipe = skinning->cascadeMaskPipelinesByDrawItem[i];
        } else if (canInstMask && item.skinBuffer == nullptr && i < instancing->cascadeMaskPipelinesByDrawItem.size() &&
                   instancing->cascadeMaskPipelinesByDrawItem[i] != nullptr) {
          const std::uint32_t minBatch = (windActive && item.windAmplitude > 0.0f) ? 1U : kMinInstancedBatchSize;
          const std::uint32_t cnt = maskInstCounts.countOf(CascadeMaskRunKey{
              instancing->cascadeMaskPipelinesByDrawItem[i], item.mesh, floatBits(item.material->alphaCutoff()),
              floatBits(item.material->baseColorFactor()[3]), floatBits(item.windAmplitude),
              floatBits(item.windHeightAnchor), floatBits(item.windFrequency)});
          if (cnt >= minBatch) effectivePipe = instancing->cascadeMaskPipelinesByDrawItem[i];
        }
        maskPipeRankBySlot[i] = maskPipeRanks.firstSeenRank(effectivePipe);
        maskMeshRankBySlot[i] = maskMeshRanks.firstSeenRank(MeshSkinKey{item.mesh, item.skinBuffer});
      }
      std::stable_sort(maskIndices.begin(), maskIndices.end(), [&](std::uint32_t a, std::uint32_t b) {
        return std::tie(maskPipeRankBySlot[a], maskMeshRankBySlot[a]) <
               std::tie(maskPipeRankBySlot[b], maskMeshRankBySlot[b]);
      });
    }
    batch.maskOrder = std::move(maskIndices);
  }
  return batches;
}

[[nodiscard]] std::optional<std::uint32_t> writeInstanceMatrices(const InstancingInput* instancing,
                                                                 std::uint32_t& instanceCursor,
                                                                 std::span<const DrawItem> items,
                                                                 std::span<const std::uint32_t> indices,
                                                                 std::uint32_t minBatchSize = kMinInstancedBatchSize) noexcept {
  if (!instancing || !instancing->instanceBuffer || !instancing->instanceBuffer->mappedData()) return std::nullopt;
  if (indices.size() < minBatchSize) return std::nullopt;
  const auto count = static_cast<std::uint32_t>(indices.size());
  if (count > instancing->maxInstances || instanceCursor > instancing->maxInstances - count) return std::nullopt;
  const std::uint32_t firstInstance = instanceCursor;
  auto* dst = static_cast<std::byte*>(instancing->instanceBuffer->mappedData()) +
              static_cast<std::size_t>(firstInstance) * kInstanceMatrixBytes;
  for (std::size_t i = 0; i < indices.size(); ++i) {
    std::memcpy(dst + i * kInstanceMatrixBytes, items[indices[i]].objectToWorld.data(), kInstanceMatrixBytes);
  }
  instanceCursor += count;
  return firstInstance;
}

[[nodiscard]] std::optional<std::uint32_t> writeSkinnedInstances(const SkinningInput* skinning,
                                                                 std::uint32_t& skinCursor,
                                                                 std::span<const DrawItem> items,
                                                                 std::span<const std::uint32_t> indices) noexcept {
  if (!skinning || !skinning->instanceBuffer || !skinning->instanceBuffer->mappedData() ||
      !skinning->jointPaletteBuffer || indices.empty()) {
    return std::nullopt;
  }
  const auto count = static_cast<std::uint32_t>(indices.size());
  if (count > skinning->maxInstances || skinCursor > skinning->maxInstances - count) return std::nullopt;
  const std::uint32_t firstInstance = skinCursor;
  auto* dst = static_cast<SkinningInstanceRecord*>(skinning->instanceBuffer->mappedData()) + firstInstance;
  for (std::size_t i = 0; i < indices.size(); ++i) {
    const DrawItem& src = items[indices[i]];
    dst[i] = SkinningInstanceRecord{src.objectToWorld, src.skinJointPaletteOffset, {}};
  }
  skinCursor += count;
  return firstInstance;
}

std::uint32_t drawDirectionalCascades(const DirectionalShadowCascadeInput& cascades, std::span<const DrawItem> items,
                                      const std::array<CascadeCasterBatch, 4>& batches,
                                      const InstancingInput* instancing, std::uint32_t& instanceCursor,
                                      const SkinningInput* skinning, std::uint32_t& skinCursor,
                                      const std::optional<FrameWindParams>& wind, rhi::CommandList& cmd) {
  std::uint32_t drawCalls = 0;
  const std::uint32_t tileSize = cascades.tileSize;
  const bool windActive = wind.has_value() && wind->active();
  const auto effectiveWindParamsFor = [&](const DrawItem& item) noexcept -> std::array<float, 4> {
    if (!windActive || item.windAmplitude <= 0.0f) return {1.0f, 0.25f, 0.15f, 1.0f};
    return {wind->params[0] * std::max(item.windFrequency, 0.0f), wind->params[1], wind->params[2], wind->params[3]};
  };
  for (std::uint32_t c = 0; c < 4; ++c) {
    const rhi::Rect2D tile{static_cast<std::int32_t>((c & 1U) * tileSize),
                           static_cast<std::int32_t>((c >> 1U) * tileSize),
                           {tileSize, tileSize}};
    cmd.setViewport(tile);
    cmd.setScissor(tile);
    const auto& viewProj = cascades.cascadeViewProjections[c];
    const auto& batch = batches[c];
    if (!batch.opaqueOrder.empty()) {
      const rhi::Pipeline* boundOpaque = nullptr;
      std::size_t cursor = 0;
      while (cursor < batch.opaqueOrder.size()) {
        const std::uint32_t index = batch.opaqueOrder[cursor];
        const DrawItem& item = items[index];
        if (item.skinBuffer != nullptr && skinning && skinning->cascadeOpaquePipeline &&
            skinning->jointPaletteBuffer) {
          std::size_t runEnd = cursor + 1;
          while (runEnd < batch.opaqueOrder.size() &&
                 items[batch.opaqueOrder[runEnd]].mesh == item.mesh &&
                 items[batch.opaqueOrder[runEnd]].skinBuffer == item.skinBuffer) {
            ++runEnd;
          }
          const std::span<const std::uint32_t> run{batch.opaqueOrder.data() + cursor, runEnd - cursor};
          if (const auto firstInstance = writeSkinnedInstances(skinning, skinCursor, items, run)) {
            if (boundOpaque != skinning->cascadeOpaquePipeline) {
              cmd.bindPipeline(*skinning->cascadeOpaquePipeline);
              cmd.bindStorageBuffer(*skinning->jointPaletteBuffer);
              boundOpaque = skinning->cascadeOpaquePipeline;
            }
            cmd.bindVertexBuffer(item.mesh->vertexBuffer());
            cmd.bindSecondaryVertexBuffer(*const_cast<rhi::Buffer*>(item.skinBuffer));
            cmd.bindInstanceBuffer(*skinning->instanceBuffer);
            cmd.bindIndexBuffer(item.mesh->indexBuffer());
            cmd.pushConstant(viewProj.data(), sizeof(viewProj));
            cmd.drawIndexedInstanced(item.mesh->indexCount(), static_cast<std::uint32_t>(run.size()), 0, 0,
                                     *firstInstance);
            ++drawCalls;
            cursor = runEnd;
            continue;
          }
        }
        if (item.skinBuffer == nullptr && instancing && instancing->cascadeOpaquePipeline) {
          std::size_t runEnd = cursor + 1;
          while (runEnd < batch.opaqueOrder.size() && items[batch.opaqueOrder[runEnd]].mesh == item.mesh &&
                 items[batch.opaqueOrder[runEnd]].skinBuffer == nullptr &&
                 sameWindProfile(items[batch.opaqueOrder[runEnd]], item)) {
            ++runEnd;
          }
          const std::span<const std::uint32_t> run{batch.opaqueOrder.data() + cursor, runEnd - cursor};
          const std::uint32_t minBatch = (windActive && item.windAmplitude > 0.0f) ? 1U : kMinInstancedBatchSize;
          if (const auto firstInstance = writeInstanceMatrices(instancing, instanceCursor, items, run, minBatch)) {
            if (boundOpaque != instancing->cascadeOpaquePipeline) {
              cmd.bindPipeline(*instancing->cascadeOpaquePipeline);
              boundOpaque = instancing->cascadeOpaquePipeline;
            }
            const InstancedCascadeOpaquePushConstants push{
                .viewProjection = viewProj,
                .windDirStrengthTime = (windActive && item.windAmplitude > 0.0f)
                                           ? wind->directionStrengthTime
                                           : std::array<float, 4>{1.0f, 0.0f, 0.0f, 0.0f},
                .windParamsEffective = effectiveWindParamsFor(item),
                .windAmplitude = windActive ? item.windAmplitude : 0.0f,
                .windHeightAnchor = item.windHeightAnchor,
            };
            cmd.bindVertexBuffer(item.mesh->vertexBuffer());
            cmd.bindInstanceBuffer(*instancing->instanceBuffer);
            cmd.bindIndexBuffer(item.mesh->indexBuffer());
            cmd.pushConstant(&push, sizeof(push));
            cmd.drawIndexedInstanced(item.mesh->indexCount(), static_cast<std::uint32_t>(run.size()), 0, 0,
                                     *firstInstance);
            ++drawCalls;
            cursor = runEnd;
            continue;
          }
        }
        if (boundOpaque != &cascades.opaquePipeline) {
          cmd.bindPipeline(cascades.opaquePipeline);
          boundOpaque = &cascades.opaquePipeline;
        }
        const auto objectToClip = multiplyShadowMatrix(viewProj, item.objectToWorld);
        cmd.bindVertexBuffer(item.mesh->vertexBuffer());
        cmd.bindIndexBuffer(item.mesh->indexBuffer());
        cmd.pushConstant(objectToClip.data(), sizeof(objectToClip));
        cmd.drawIndexed(item.mesh->indexCount());
        ++drawCalls;
        ++cursor;
      }
    }
    if (!batch.maskOrder.empty()) {
      const rhi::Pipeline* boundPipeline = nullptr;
      std::size_t cursor = 0;
      while (cursor < batch.maskOrder.size()) {
        const std::uint32_t index = batch.maskOrder[cursor];
        const DrawItem& item = items[index];
        rhi::Pipeline* skinMaskPipeline =
            (item.skinBuffer != nullptr && skinning && skinning->jointPaletteBuffer &&
             index < skinning->cascadeMaskPipelinesByDrawItem.size())
                ? skinning->cascadeMaskPipelinesByDrawItem[index]
                : nullptr;
        if (skinMaskPipeline != nullptr) {
          const float cutoff = item.material->alphaCutoff();
          const float baseAlpha = item.material->baseColorFactor()[3];
          std::size_t runEnd = cursor + 1;
          while (runEnd < batch.maskOrder.size()) {
            const std::uint32_t nextIdx = batch.maskOrder[runEnd];
            const DrawItem& nextItem = items[nextIdx];
            if (nextIdx >= skinning->cascadeMaskPipelinesByDrawItem.size() ||
                skinning->cascadeMaskPipelinesByDrawItem[nextIdx] != skinMaskPipeline) {
              break;
            }
            if (nextItem.mesh != item.mesh || nextItem.skinBuffer != item.skinBuffer ||
                nextItem.material->alphaCutoff() != cutoff || nextItem.material->baseColorFactor()[3] != baseAlpha) {
              break;
            }
            ++runEnd;
          }
          const std::span<const std::uint32_t> run{batch.maskOrder.data() + cursor, runEnd - cursor};
          if (const auto firstInstance = writeSkinnedInstances(skinning, skinCursor, items, run)) {
            if (skinMaskPipeline != boundPipeline) {
              cmd.bindPipeline(*skinMaskPipeline);
              cmd.bindTexture(0, *item.material->sampledTexture(), *item.material->sampler());
              cmd.bindStorageBuffer(*skinning->jointPaletteBuffer);
              boundPipeline = skinMaskPipeline;
            }
            const MaskShadowPushConstants push{viewProj, cutoff, baseAlpha, {0.0f, 0.0f}};
            cmd.bindVertexBuffer(item.mesh->vertexBuffer());
            cmd.bindSecondaryVertexBuffer(*const_cast<rhi::Buffer*>(item.skinBuffer));
            cmd.bindInstanceBuffer(*skinning->instanceBuffer);
            cmd.bindIndexBuffer(item.mesh->indexBuffer());
            cmd.pushConstant(&push, sizeof(push));
            cmd.drawIndexedInstanced(item.mesh->indexCount(), static_cast<std::uint32_t>(run.size()), 0, 0,
                                     *firstInstance);
            ++drawCalls;
            cursor = runEnd;
            continue;
          }
        }
        rhi::Pipeline* instMaskPipeline =
            (item.skinBuffer == nullptr && instancing && index < instancing->cascadeMaskPipelinesByDrawItem.size())
                ? instancing->cascadeMaskPipelinesByDrawItem[index]
                : nullptr;
        if (instMaskPipeline != nullptr) {
          const float cutoff = item.material->alphaCutoff();
          const float baseAlpha = item.material->baseColorFactor()[3];
          std::size_t runEnd = cursor + 1;
          while (runEnd < batch.maskOrder.size()) {
            const std::uint32_t nextIdx = batch.maskOrder[runEnd];
            const DrawItem& nextItem = items[nextIdx];
            if (nextIdx >= instancing->cascadeMaskPipelinesByDrawItem.size() ||
                instancing->cascadeMaskPipelinesByDrawItem[nextIdx] != instMaskPipeline) {
              break;
            }
            if (nextItem.mesh != item.mesh || nextItem.skinBuffer != nullptr ||
                nextItem.material->alphaCutoff() != cutoff || nextItem.material->baseColorFactor()[3] != baseAlpha ||
                !sameWindProfile(nextItem, item)) {
              break;
            }
            ++runEnd;
          }
          const std::span<const std::uint32_t> run{batch.maskOrder.data() + cursor, runEnd - cursor};
          const std::uint32_t minBatch = (windActive && item.windAmplitude > 0.0f) ? 1U : kMinInstancedBatchSize;
          if (const auto firstInstance = writeInstanceMatrices(instancing, instanceCursor, items, run, minBatch)) {
            if (instMaskPipeline != boundPipeline) {
              cmd.bindPipeline(*instMaskPipeline);
              cmd.bindTexture(0, *item.material->sampledTexture(), *item.material->sampler());
              boundPipeline = instMaskPipeline;
            }
            const InstancedCascadeMaskPushConstants push{
                .viewProjection = viewProj,
                .alphaCutoff = cutoff,
                .baseColorAlpha = baseAlpha,
                .windAmplitude = windActive ? item.windAmplitude : 0.0f,
                .windHeightAnchor = item.windHeightAnchor,
                .windDirStrengthTime = (windActive && item.windAmplitude > 0.0f)
                                           ? wind->directionStrengthTime
                                           : std::array<float, 4>{1.0f, 0.0f, 0.0f, 0.0f},
                .windParamsEffective = effectiveWindParamsFor(item),
            };
            cmd.bindVertexBuffer(item.mesh->vertexBuffer());
            cmd.bindInstanceBuffer(*instancing->instanceBuffer);
            cmd.bindIndexBuffer(item.mesh->indexBuffer());
            cmd.pushConstant(&push, sizeof(push));
            cmd.drawIndexedInstanced(item.mesh->indexCount(), static_cast<std::uint32_t>(run.size()), 0, 0,
                                     *firstInstance);
            ++drawCalls;
            cursor = runEnd;
            continue;
          }
        }
        rhi::Pipeline* pipeline = cascades.maskPipelinesByDrawItem[index];
        if (pipeline != boundPipeline) {
          cmd.bindPipeline(*pipeline);
          cmd.bindTexture(0, *item.material->sampledTexture(), *item.material->sampler());
          boundPipeline = pipeline;
        }
        const MaskShadowPushConstants push{multiplyShadowMatrix(viewProj, item.objectToWorld),
                                           item.material->alphaCutoff(), item.material->baseColorFactor()[3],
                                           {0.0f, 0.0f}};
        cmd.bindVertexBuffer(item.mesh->vertexBuffer());
        cmd.bindIndexBuffer(item.mesh->indexBuffer());
        cmd.pushConstant(&push, sizeof(push));
        cmd.drawIndexed(item.mesh->indexCount());
        ++drawCalls;
        ++cursor;
      }
    }
  }
  return drawCalls;
}

void drawLocalShadow(const LocalShadowInput& light, rhi::CommandList& cmd) {
  cmd.bindPipeline(light.casterPipeline);
  std::vector<const DrawItem*> casters;
  casters.reserve(light.casters.size());
  for (const DrawItem& item : light.casters) {
    if (item.material->alphaMode() == MaterialAlphaMode::Opaque && intersectsPointLightRange(item, light.position, light.range))
      casters.push_back(&item);
  }

  for (std::uint32_t face = 0; face < kShadowFaces.size(); ++face) {
    const auto matrix = shadowFaceMatrix(kShadowFaces[face], light.position, light.range);
    const rhi::Rect2D tile{static_cast<std::int32_t>((face % 3) * kLocalShadowTileSize),
                           static_cast<std::int32_t>((face / 3) * kLocalShadowTileSize),
                           {kLocalShadowTileSize, kLocalShadowTileSize}};
    cmd.setViewport(tile);
    cmd.setScissor(tile);
    for (const DrawItem* item : casters) {
      const auto clip = multiplyShadowMatrix(matrix, item->objectToWorld);
      const auto& bounds = item->mesh->localBounds();
      if (bounds && !canIntersectFace(*bounds, clip)) continue;
      bool bound = false;
      const auto draw = [&](std::uint32_t first, std::uint32_t count) {
        if (!bound) {
          cmd.bindVertexBuffer(item->mesh->vertexBuffer());
          cmd.bindIndexBuffer(item->mesh->indexBuffer());
          cmd.pushConstant(clip.data(), sizeof(clip));
          bound = true;
        }
        cmd.drawIndexed(count, first, 0);
      };
      const auto spans = item->mesh->indexBounds();
      if (spans.empty()) {
        draw(0, item->mesh->indexCount());
        continue;
      }
      std::uint32_t first = 0;
      std::uint32_t count = 0;
      for (const auto& span : spans) {
        const bool intersects = canIntersectFace(span.bounds, clip) &&
            intersectsPointLightRange(span.bounds, item->objectToWorld, light.position, light.range);
        if (!intersects) {
          if (count) draw(first, count);
          count = 0;
          continue;
        }
        if (!count) first = span.firstIndex;
        count += span.indexCount;
      }
      if (count) draw(first, count);
    }
  }
}

#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
// Spec 0059 / ADR-0115 D4 (Spec 0059 Q7): the draw pass's non-blended items,
// then its blended items back to front (ADR-0090 Decision 2), are two
// contiguous runs of the draw order, so "Opaque" and "Transparent" are two
// regions that follow it -- nothing is reordered and no command changes. The
// pass itself is not split. "Transparent" begins at the first blended item.
class DrawRegions {
 public:
  explicit DrawRegions(atlantis::rhi::CommandList& cmd) : cmd_(cmd) { cmd_.beginRegion("Opaque"); }
  ~DrawRegions() { cmd_.endRegion(); }
  DrawRegions(const DrawRegions&) = delete;
  DrawRegions& operator=(const DrawRegions&) = delete;

  void onItem(bool blended) {
    if (blended && !transparent_) {
      cmd_.endRegion();
      cmd_.beginRegion("Transparent");
      transparent_ = true;
    }
  }

 private:
  atlantis::rhi::CommandList& cmd_;
  bool transparent_ = false;
};
#endif

// Fixed, Renderer-internal constant (not a caller-configurable parameter
// this round -- consistent with Spec 0007's own minimal-material scope; a
// future spec may expose it).
constexpr atlantis::rhi::ClearColorValue kBackgroundClearColor{0.05f, 0.05f, 0.08f, 1.0f};

// objectToWorld is column-major (translation at [12..14]), the layout
// every caller writes it in.
[[nodiscard]] std::array<float, 3> transformPoint(const std::array<float, 16>& m, const std::array<float, 3>& p) {
  return {m[0] * p[0] + m[4] * p[1] + m[8] * p[2] + m[12], m[1] * p[0] + m[5] * p[1] + m[9] * p[2] + m[13],
          m[2] * p[0] + m[6] * p[1] + m[10] * p[2] + m[14]};
}

[[nodiscard]] const rhi::Pipeline* effectivePrimaryPipeline(
    std::size_t index, const DrawItem& item, const LocalShadowInput* localShadow, const PlanarReflectionInput* planar,
    const AmbientOcclusionInput* ambientOcclusion, const ScreenSpaceDiffuseGiInput* diffuseGi,
    const DeferredFrameInput* opaqueProbe) noexcept {
  if (opaqueProbe != nullptr) return &item.material->pipeline();
  if (diffuseGi != nullptr) {
    return index < diffuseGi->materialPipelines.size() ? diffuseGi->materialPipelines[index] : nullptr;
  }
  const bool receivesPlanar = planar != nullptr && planar->receiverPipeline != nullptr && item.planarReceiver;
  const bool receivesLocalShadow = localShadow != nullptr && !receivesPlanar && item.localShadowPipeline != nullptr;
  const rhi::Pipeline* pipeline = receivesPlanar ? planar->receiverPipeline
                                                 : receivesLocalShadow ? item.localShadowPipeline
                                                                       : &item.material->pipeline();
  if (ambientOcclusion != nullptr && !receivesPlanar && index < ambientOcclusion->receivers.size() &&
      ambientOcclusion->receivers[index].pipeline != nullptr) {
    pipeline = ambientOcclusion->receivers[index].pipeline;
  }
  return pipeline;
}

struct MainInstRunKey {
  std::uint8_t modeBucket = 0U;  // 0=Opaque, 1=Mask, 2=Additive
  std::uint8_t deferredAoExcluded = 0U;
  std::uint32_t aoBinding = 0U;
  const rhi::Pipeline* instPipeline = nullptr;
  const Material* material = nullptr;
  const Mesh* mesh = nullptr;
  const rhi::Pipeline* localShadowPipeline = nullptr;
  const rhi::Pipeline* aoPipeline = nullptr;
  std::uint32_t windAmp = 0U;
  std::uint32_t windAnchor = 0U;
  std::uint32_t windFreq = 0U;
  friend bool operator==(const MainInstRunKey&, const MainInstRunKey&) = default;
};

struct MainInstRunKeyHash {
  std::size_t operator()(const MainInstRunKey& k) const noexcept {
    std::size_t h = std::hash<const void*>{}(k.instPipeline);
    h = hashCombine(h, std::hash<const void*>{}(k.material));
    h = hashCombine(h, std::hash<const void*>{}(k.mesh));
    h = hashCombine(h, std::hash<const void*>{}(k.localShadowPipeline));
    h = hashCombine(h, std::hash<const void*>{}(k.aoPipeline));
    h = hashCombine(h, (static_cast<std::size_t>(k.modeBucket) << 16) |
                           (static_cast<std::size_t>(k.deferredAoExcluded) << 8) | k.aoBinding);
    h = hashCombine(h, k.windAmp);
    h = hashCombine(h, k.windAnchor);
    return hashCombine(h, k.windFreq);
  }
};

// Plan 0042 Milestone 3 (Plan 0042 P3), extended by Spec 0198 / ADR 0239 D1-D2
// and Spec 0390 / ADR 0415 D1: conservative primary-view frustum culling and
// deterministic first-seen effective-pipeline state sorting of non-blended draws,
// preserving original drawItems indices and back-to-front Blend order.
[[nodiscard]] std::vector<std::uint32_t> drawOrderFor(
    std::span<const DrawItem> drawItems, const std::optional<std::array<float, 3>>& cameraWorldPosition,
    const std::optional<std::array<float, 16>>& primaryFrustumClip, const LocalShadowInput* localShadow,
    const PlanarReflectionInput* planar, const AmbientOcclusionInput* ambientOcclusion,
    const ScreenSpaceDiffuseGiInput* diffuseGi, const DeferredFrameInput* opaqueProbe,
    const InstancingInput* instancing, const SkinningInput* skinning,
    const DeferredProbeWorldGiInput* activeProbeWorldGi, std::span<rhi::Pipeline* const> activeProbeGiPipelines,
    std::span<const std::uint8_t> lodCulledMask, std::span<const std::uint8_t> selectedLodLevels,
    FrameDrawStats& stats) {
  std::vector<DrawSortInput> sortInputs(drawItems.size());
  std::vector<std::uint32_t> nonBlendIndices;
  nonBlendIndices.reserve(drawItems.size());

  const bool instActive = instancing && !instancing->mainPipelinesByDrawItem.empty() && instancing->instanceBuffer &&
                          instancing->instanceBuffer->mappedData();
  const bool skinActive = skinning && !skinning->mainPipelinesByDrawItem.empty() && skinning->jointPaletteBuffer &&
                          skinning->instanceBuffer && skinning->instanceBuffer->mappedData();
  const bool withGi = diffuseGi != nullptr;

  const auto eligibleSkinPipeline = [&](std::size_t i, const DrawItem& item) noexcept -> const rhi::Pipeline* {
    if (!skinActive || item.skinBuffer == nullptr || i >= skinning->mainPipelinesByDrawItem.size()) return nullptr;
    if (opaqueProbe != nullptr) {
      const auto layout = item.material->pushConstantLayout();
      if (layout == MaterialPushConstantLayout::PbrTerrainSplat ||
          layout == MaterialPushConstantLayout::PbrTerrainSplatArray) {
        return nullptr;
      }
      return skinning->mainPipelinesByDrawItem[i];
    }
    const bool receivesPlanar = planar != nullptr && planar->receiverPipeline != nullptr && item.planarReceiver;
    if (receivesPlanar || withGi) return nullptr;
    return skinning->mainPipelinesByDrawItem[i];
  };

  const auto eligibleInstPipeline = [&](std::size_t i, const DrawItem& item) noexcept -> const rhi::Pipeline* {
    if (!instActive || item.skinBuffer != nullptr || item.hasEmissiveOverride ||
        i >= instancing->mainPipelinesByDrawItem.size()) {
      return nullptr;
    }
    if (opaqueProbe != nullptr) {
      const auto layout = item.material->pushConstantLayout();
      if (layout == MaterialPushConstantLayout::PbrTerrainSplat ||
          layout == MaterialPushConstantLayout::PbrTerrainSplatArray) {
        return nullptr;
      }
      return instancing->mainPipelinesByDrawItem[i];
    }
    const bool receivesPlanar = planar != nullptr && planar->receiverPipeline != nullptr && item.planarReceiver;
    if (receivesPlanar || withGi) return nullptr;
    if (item.material->alphaMode() != MaterialAlphaMode::Additive && ambientOcclusion == nullptr &&
        activeProbeWorldGi != nullptr && i < activeProbeGiPipelines.size() && activeProbeGiPipelines[i] != nullptr) {
      return nullptr;
    }
    return instancing->mainPipelinesByDrawItem[i];
  };

  const auto makeMainInstKey = [&](std::size_t i, const DrawItem& item, const rhi::Pipeline* instPipe) noexcept {
    const auto mode = item.material->alphaMode();
    const std::uint8_t bucket = mode == MaterialAlphaMode::Additive ? 2U : (mode == MaterialAlphaMode::Mask ? 1U : 0U);
    const std::uint8_t defExcl = (opaqueProbe != nullptr && !opaqueProbe->aoReceivers.empty() &&
                                  i < opaqueProbe->aoReceivers.size() && !opaqueProbe->aoReceivers[i])
                                     ? 1U
                                     : 0U;
    const rhi::Pipeline* lsPipe = (localShadow != nullptr && opaqueProbe == nullptr) ? item.localShadowPipeline : nullptr;
    const rhi::Pipeline* aoPipe =
        (ambientOcclusion != nullptr && opaqueProbe == nullptr && mode != MaterialAlphaMode::Additive &&
         i < ambientOcclusion->receivers.size())
            ? ambientOcclusion->receivers[i].pipeline
            : nullptr;
    const std::uint32_t aoBind =
        (ambientOcclusion != nullptr && opaqueProbe == nullptr && mode != MaterialAlphaMode::Additive &&
         i < ambientOcclusion->receivers.size())
            ? ambientOcclusion->receivers[i].binding
            : 0U;
    return MainInstRunKey{bucket, defExcl, aoBind, instPipe, item.material, item.mesh, lsPipe, aoPipe,
                          floatBits(item.windAmplitude), floatBits(item.windHeightAnchor),
                          floatBits(item.windFrequency)};
  };

  FlatRankTable<MainInstRunKey, MainInstRunKeyHash> instCounts(16U);
  for (std::size_t i = 0; i < drawItems.size(); ++i) {
    const DrawItem& item = drawItems[i];
    if (primaryFrustumClip.has_value() && !overlapsViewFrustum(*primaryFrustumClip, item)) {
      sortInputs[i].visible = false;
      ++stats.primaryCulled;
      continue;
    }
    if (!lodCulledMask.empty() && lodCulledMask[i] != 0U) {
      sortInputs[i].visible = false;
      ++stats.primaryCulled;
      ++stats.primaryLodCulled;
      continue;
    }
    ++stats.primaryDrawn;
    if (!selectedLodLevels.empty() && selectedLodLevels[i] < kMaxMeshLodLevels) {
      ++stats.primaryLodCounts[selectedLodLevels[i]];
    }
    if (item.material->alphaMode() == MaterialAlphaMode::Blend) {
      sortInputs[i].blended = true;
      sortInputs[i].worldSortPoint = transformPoint(item.objectToWorld, item.mesh->localBoundsCentre());
      continue;
    }
    nonBlendIndices.push_back(static_cast<std::uint32_t>(i));
    if (const rhi::Pipeline* instPipe = eligibleInstPipeline(i, item)) {
      instCounts.increment(makeMainInstKey(i, item, instPipe));
    }
  }

  FlatRankTable<const rhi::Pipeline*> pipelineRanks(8U);
  FlatRankTable<const Material*> materialRanks(16U);
  FlatRankTable<MeshSkinKey, MeshSkinKeyHash> meshRanks(16U);
  for (const std::uint32_t i : nonBlendIndices) {
    const DrawItem& item = drawItems[i];
    const bool isAdditive = item.material->alphaMode() == MaterialAlphaMode::Additive;
    const rhi::Pipeline* pipeline = nullptr;
    if (const rhi::Pipeline* skinPipe = eligibleSkinPipeline(i, item)) {
      pipeline = skinPipe;
    } else if (const rhi::Pipeline* instPipe = eligibleInstPipeline(i, item);
               instPipe != nullptr && instCounts.countOf(makeMainInstKey(i, item, instPipe)) >= kMinInstancedBatchSize) {
      pipeline = instPipe;
    } else if (isAdditive) {
      pipeline = (localShadow != nullptr && item.localShadowPipeline != nullptr) ? item.localShadowPipeline
                                                                                 : &item.material->pipeline();
    } else {
      pipeline = effectivePrimaryPipeline(i, item, localShadow, planar, ambientOcclusion, diffuseGi, opaqueProbe);
    }

    if (isAdditive) {
      sortInputs[i].additive = true;
    } else {
      sortInputs[i].alphaMasked = item.material->alphaMode() == MaterialAlphaMode::Mask;
    }
    sortInputs[i].pipelineRank = pipelineRanks.firstSeenRank(pipeline);
    sortInputs[i].materialRank = materialRanks.firstSeenRank(item.material);
    sortInputs[i].meshRank = meshRanks.firstSeenRank(MeshSkinKey{item.mesh, item.skinBuffer});
  }
  return computeDrawOrder(sortInputs, cameraWorldPosition);
}

// Spec 0198 / ADR 0239 D1-D2, extended by Spec 0390 / ADR 0415 D2: independent
// directional shadow-caster culling and pipeline-aware first-seen mesh grouping.
[[nodiscard]] std::vector<std::uint32_t> shadowCasterOrderFor(
    std::span<const DrawItem> shadowCasterDrawItems, const std::optional<std::array<float, 16>>& shadowFrustumClip,
    std::span<const std::uint8_t> lodCulledMask, const rhi::Pipeline& baseShadowPipeline,
    const InstancingInput* instancing, const SkinningInput* skinning, FrameDrawStats& stats) {
  std::vector<ShadowCasterSortInput> sortInputs(shadowCasterDrawItems.size());
  std::vector<std::uint32_t> visibleIndices;
  visibleIndices.reserve(shadowCasterDrawItems.size());
  const bool canInst = instancing && instancing->shadowCastPipeline && instancing->instanceBuffer &&
                       instancing->instanceBuffer->mappedData();
  const bool canSkin = skinning && skinning->shadowCastPipeline && skinning->jointPaletteBuffer &&
                       skinning->instanceBuffer && skinning->instanceBuffer->mappedData();
  FlatRankTable<const Mesh*> meshCounts(16U);

  for (std::size_t i = 0; i < shadowCasterDrawItems.size(); ++i) {
    const DrawItem& item = shadowCasterDrawItems[i];
    // Plan 0042 Milestone 3 (Spec 0042 R8): a blended surface casts no shadow.
    if (isBlended(item)) {
      sortInputs[i].visible = false;
      continue;
    }
    if (!lodCulledMask.empty() && lodCulledMask[i] != 0U) {
      sortInputs[i].visible = false;
      ++stats.shadowCasterCulled;
      continue;
    }
    if (shadowFrustumClip.has_value() && !overlapsViewFrustum(*shadowFrustumClip, item)) {
      sortInputs[i].visible = false;
      ++stats.shadowCasterCulled;
      continue;
    }
    ++stats.shadowCasterDrawn;
    visibleIndices.push_back(static_cast<std::uint32_t>(i));
    if (canInst && item.skinBuffer == nullptr) meshCounts.increment(item.mesh);
  }

  FlatRankTable<const rhi::Pipeline*> pipelineRanks(4U);
  FlatRankTable<MeshSkinKey, MeshSkinKeyHash> meshRanks(16U);
  for (const std::uint32_t i : visibleIndices) {
    const DrawItem& item = shadowCasterDrawItems[i];
    const rhi::Pipeline* effectivePipe = &baseShadowPipeline;
    if (canSkin && item.skinBuffer != nullptr) {
      effectivePipe = skinning->shadowCastPipeline;
    } else if (canInst && item.skinBuffer == nullptr && meshCounts.countOf(item.mesh) >= kMinInstancedBatchSize) {
      effectivePipe = instancing->shadowCastPipeline;
    }
    sortInputs[i].pipelineRank = pipelineRanks.firstSeenRank(effectivePipe);
    sortInputs[i].meshRank = meshRanks.firstSeenRank(MeshSkinKey{item.mesh, item.skinBuffer});
  }
  return computeShadowCasterOrder(sortInputs);
}

enum class DrawView { Main, MainWithPlanar, Reflected, DeferredPassthrough };

struct AmbientOcclusionDrawBinding {
  const AmbientOcclusionInput& input;
  AmbientOcclusionReceiver receiver;
};

// The ordinary and reflected draw instantiations have no per-draw AO arguments.
struct BlendProbeGiBinding {
  rhi::Pipeline* pipeline = nullptr;
  const DeferredProbeWorldGiInput* probeGi = nullptr;
};

template <DrawView view, bool diffuseGi = false, class... ExtraBinding>
void drawOne(rhi::CommandList& cmd, const DrawItem& item, rhi::Buffer& cameraUniformBuffer,
             const EnvironmentLighting* environmentLighting, rhi::ShadowMap& shadowMap,
             rhi::Sampler& shadowMapSampler, const LocalShadowInput* localShadow,
             const PlanarReflectionInput* planar, rhi::Pipeline* giPipeline, const ExtraBinding&... extraBinding) {
  static_assert(sizeof...(ExtraBinding) <= 1);
  bool receivesPlanar = false;
  if constexpr (view == DrawView::MainWithPlanar) {
    receivesPlanar = planar != nullptr && planar->receiverPipeline != nullptr && item.planarReceiver;
  }
  const bool receivesLocalShadow = localShadow && !receivesPlanar &&
      (view == DrawView::DeferredPassthrough ? item.material->isLitTextured() : item.localShadowPipeline != nullptr);
  if constexpr (view == DrawView::Reflected) {
    cmd.bindPipeline(item.planarProducerPipeline ? *item.planarProducerPipeline : item.material->pipeline());
  } else {
    rhi::Pipeline* pipeline = receivesPlanar ? planar->receiverPipeline
        : receivesLocalShadow ? item.localShadowPipeline : &item.material->pipeline();
    if constexpr (sizeof...(ExtraBinding) != 0) {
      const auto& extra = (extraBinding, ...);
      using ExtraT = std::decay_t<decltype(extra)>;
      if constexpr (std::is_same_v<ExtraT, BlendProbeGiBinding>) {
        if (extra.pipeline && !receivesPlanar) pipeline = extra.pipeline;
      } else {
        if (extra.receiver.pipeline && !receivesPlanar) pipeline = extra.receiver.pipeline;
      }
    }
    if constexpr (diffuseGi) pipeline = giPipeline;
    if constexpr (view == DrawView::DeferredPassthrough) pipeline = &item.material->pipeline();
    cmd.bindPipeline(*pipeline);
  }
  cmd.bindVertexBuffer(item.mesh->vertexBuffer());
  cmd.bindIndexBuffer(item.mesh->indexBuffer());
  cmd.bindUniformBuffer(receivesPlanar ? planar->receiverCamera : cameraUniformBuffer);
  if (receivesPlanar) cmd.bindTexture(planar->textureBinding, planar->color, planar->sampler);
  if (receivesLocalShadow)
    cmd.bindTexture(view == DrawView::DeferredPassthrough ? 2U : item.localShadowBinding, localShadow->atlas, localShadow->sampler);
  if constexpr (sizeof...(ExtraBinding) != 0) {
    const auto& extra = (extraBinding, ...);
    using ExtraT = std::decay_t<decltype(extra)>;
    if constexpr (std::is_same_v<ExtraT, BlendProbeGiBinding>) {
      if (extra.pipeline && extra.probeGi && !receivesPlanar) {
        cmd.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, extra.probeGi->paramsBuffer);
        cmd.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding + 1U, extra.probeGi->currProbeBuffer);
      }
    } else if (extra.receiver.pipeline && !receivesPlanar) {
      cmd.bindTexture(extra.receiver.binding, extra.input.visibility, extra.input.sampler);
    }
  }
  // Spec 0016/D3: an untextured Material (sampledTexture() == nullptr)
  // skips this call entirely -- bindTexture() is never invoked, and
  // the existing one-binding descriptor set layout path is exercised
  // exactly as before this Spec.
  if (item.material->sampledTexture() != nullptr) {
    cmd.bindTexture(1, *item.material->sampledTexture(), *item.material->sampler());
  }
  switch (item.material->environmentBinding()) {
    case MaterialEnvironmentBinding::None:
      break;
    case MaterialEnvironmentBinding::Ibl:
      if (environmentLighting == nullptr) {
        ATLANTIS_CHECK_MSG(false, "an IBL Material requires frame-scoped EnvironmentLighting");
      } else {
        cmd.bindTexture(2, environmentLighting->prefilteredEnvironment,
                        environmentLighting->environmentSampler);
        cmd.bindTexture(3, environmentLighting->dfgLut, environmentLighting->dfgSampler);
      }
      break;
  }
  // Plan 0027 Milestone 9 (ADR-0072 D-1/P6): the shadow-map binding
  // index is decided by this Material's own environmentBinding()
  // above, never a new MaterialKind -- pbr_direct_lit/pbr_ibl share
  // one MaterialPushConstantLayout::PbrDirectLit value and are
  // distinguished only by environmentBinding() (None vs Ibl), which
  // already drove the texture(2)/texture(3) binds immediately above.
  if (item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrDirectLit ||
      item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplat ||
      item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplatArray) {
    const std::uint32_t shadowBinding =
        item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 4U : 2U;
    cmd.bindTexture(shadowBinding, shadowMap, shadowMapSampler);
  }
  if (const auto* terrain = item.material->terrainSplat()) {
    const std::uint32_t baseBinding =
        item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 5U : 3U;
    cmd.bindTexture(baseBinding + 0U, *terrain->macroTintMap, *item.material->sampler());
    cmd.bindTexture(baseBinding + 1U, *terrain->layerAlbedoHeightAtlas, *item.material->sampler());
    cmd.bindTexture(baseBinding + 2U, *terrain->layerNormalAtlas, *item.material->sampler());
    cmd.bindTexture(baseBinding + 3U, *terrain->layerArmAtlas, *item.material->sampler());
  }
  if (const auto* terrainArr = item.material->terrainSplatArray()) {
    const std::uint32_t baseBinding =
        item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 5U : 3U;
    cmd.bindTexture(baseBinding + 0U, *terrainArr->splatWeightMap1, *item.material->sampler());
    cmd.bindTexture(baseBinding + 1U, *terrainArr->macroTintMap, *item.material->sampler());
    cmd.bindTexture(baseBinding + 2U, *terrainArr->layerAlbedoHeightArray, *item.material->sampler());
    cmd.bindTexture(baseBinding + 3U, *terrainArr->layerNormalArray, *item.material->sampler());
    cmd.bindTexture(baseBinding + 4U, *terrainArr->layerArmArray, *item.material->sampler());
  }
  // Plan 0029 Section P14 (ADR-0074 Section 2): the normal-map
  // binding, at the same conditional-index pattern the shadow map
  // above already establishes -- reuses material.sampler(), the
  // same VkSampler handle already bound at binding 1 for base
  // color (ordinary, valid Vulkan usage, not a new RHI capability).
  // Plan 0035 Milestone 2/ADR-0081, widened by Milestones 3/4:
  // PbrClearcoat, PbrSheen, and PbrAnisotropic all have this same,
  // different binding layout -- no shadow-map binding at all (this
  // Milestone's own disclosed IBL-only, no-shadow scope, Spec 0035
  // Non-Goals), so their normal map always sits at binding 4
  // (base@1, env@2, dfg@3, normal@4) regardless of
  // environmentBinding() -- a real PbrClearcoat/PbrSheen/
  // PbrAnisotropic material is always IBL-bound this round
  // (selectShaderPair()'s own ATLANTIS_CHECK, material_realization.cpp).
  if (item.material->normalMapTexture() != nullptr) {
    std::uint32_t normalMapBinding = 0;
    if (item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrClearcoat ||
        item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrSheen ||
        item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrAnisotropic) {
      normalMapBinding = 4U;
    } else {
      normalMapBinding = item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 5U : 3U;
    }
    cmd.bindTexture(normalMapBinding, *item.material->normalMapTexture(), *item.material->sampler());
  }
  // Plan 0046 Milestone 1 (ADR-0096): the emissive texture, one binding
  // past the normal map (or where the normal map would be) -- the
  // same conditional-index pattern, through the same sampler.
  if (item.material->emissiveTexture() != nullptr) {
    std::uint32_t emissiveBinding = 0;
    if (item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrClearcoat ||
        item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrSheen ||
        item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrAnisotropic) {
      emissiveBinding = 4U;
    } else {
      emissiveBinding = item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 5U : 3U;
    }
    if (item.material->normalMapTexture() != nullptr) ++emissiveBinding;
    cmd.bindTexture(emissiveBinding, *item.material->emissiveTexture(), *item.material->sampler());
  }
  if (item.material->metallicRoughnessMap() || item.material->occlusionMap()) {
    auto binding = item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 6u : 4u;
    if (item.material->normalMapTexture()) ++binding;
    if (const auto* packed = item.material->metallicRoughnessMap())
      cmd.bindTexture(binding++, *packed, *item.material->sampler());
    if (const auto* occlusion = item.material->occlusionMap())
      cmd.bindTexture(binding, *occlusion, *item.material->sampler());
  }
  // Plan 0023 Milestone 5 (Spec 0023 D9's own Accepted Correction):
  // an exhaustive switch, no default: label -- this repository's own
  // /w14062 /WX already makes a missed MaterialPushConstantLayout
  // case a compile error, exercised here exactly as
  // selectShaderPair()'s own switch already exercises it. Never a
  // new DrawItem field (D10, reaffirmed) -- objectToWorld is read
  // from the existing item.objectToWorld in both arms.
  switch (item.material->pushConstantLayout()) {
    case MaterialPushConstantLayout::ObjectToWorldOnly:
      cmd.pushConstant(item.objectToWorld.data(), item.objectToWorld.size() * sizeof(float));
      break;
    case MaterialPushConstantLayout::PbrDirectLit: {
      PbrPushConstants payload;
      std::copy(item.objectToWorld.begin(), item.objectToWorld.end(), std::begin(payload.objectToWorld));
      const auto& baseColorFactor = item.material->baseColorFactor();
      std::copy(baseColorFactor.begin(), baseColorFactor.end(), std::begin(payload.baseColorFactor));
      payload.metallicFactor = item.material->metallicFactor();
      payload.roughnessFactor = item.material->roughnessFactor();
      const auto& emissiveFactor =
          item.hasEmissiveOverride ? item.emissiveOverride : item.material->emissiveFactor();  // Plan 0041 / Spec 0339
      std::copy(emissiveFactor.begin(), emissiveFactor.end(), std::begin(payload.emissiveFactor));
      payload.alphaCutoff = item.material->alphaCutoff();  // Plan 0042 Milestone 2
      payload.mirrorBackfaceNormal = item.material->mirrorBackfaceNormal() ? 1.0f : 0.0f;
      payload.windAmplitude = item.windAmplitude;
      payload.windHeightAnchor = item.windHeightAnchor;
      payload.windFrequency = item.windFrequency;
      cmd.pushConstant(&payload, sizeof(payload));
      break;
    }
    // Plan 0035 Milestone 2/ADR-0081: PbrClearcoat's own,
    // independent 96-byte payload -- objectToWorld from
    // item.objectToWorld exactly like every other arm here, never
    // a new DrawItem field (D10, reaffirmed).
    case MaterialPushConstantLayout::PbrClearcoat: {
      PbrClearcoatPushConstants payload;
      std::copy(item.objectToWorld.begin(), item.objectToWorld.end(), std::begin(payload.objectToWorld));
      const auto& baseColorFactor = item.material->baseColorFactor();
      std::copy(baseColorFactor.begin(), baseColorFactor.end(), std::begin(payload.baseColorFactor));
      payload.metallicFactor = item.material->metallicFactor();
      payload.roughnessFactor = item.material->roughnessFactor();
      payload.clearcoatFactor = item.material->clearcoatFactor();
      payload.clearcoatRoughness = item.material->clearcoatRoughness();
      const auto& emissiveFactor = item.hasEmissiveOverride ? item.emissiveOverride : item.material->emissiveFactor();
      std::copy(emissiveFactor.begin(), emissiveFactor.end(), std::begin(payload.emissiveFactor));
      payload.alphaCutoff = item.material->alphaCutoff();
      cmd.pushConstant(&payload, sizeof(payload));
      break;
    }
    // Plan 0035 Milestone 3/ADR-0081: PbrSheen's own, independent
    // 112-byte payload (PbrSheenPushConstants's own real, measured
    // layout -- see that struct's own top comment) -- objectToWorld
    // from item.objectToWorld exactly like every other arm here.
    case MaterialPushConstantLayout::PbrSheen: {
      PbrSheenPushConstants payload;
      std::copy(item.objectToWorld.begin(), item.objectToWorld.end(), std::begin(payload.objectToWorld));
      const auto& baseColorFactor = item.material->baseColorFactor();
      std::copy(baseColorFactor.begin(), baseColorFactor.end(), std::begin(payload.baseColorFactor));
      payload.metallicFactor = item.material->metallicFactor();
      payload.roughnessFactor = item.material->roughnessFactor();
      const auto& sheenColor = item.material->sheenColor();
      std::copy(sheenColor.begin(), sheenColor.end(), std::begin(payload.sheenColor));
      payload.sheenRoughness = item.material->sheenRoughness();
      const auto& emissiveFactor = item.hasEmissiveOverride ? item.emissiveOverride : item.material->emissiveFactor();
      std::copy(emissiveFactor.begin(), emissiveFactor.end(), std::begin(payload.emissiveFactor));
      payload.alphaCutoff = item.material->alphaCutoff();
      cmd.pushConstant(&payload, sizeof(payload));
      break;
    }
    // Plan 0035 Milestone 4/ADR-0081: PbrAnisotropic's own,
    // independent 96-byte payload (PbrAnisotropicPushConstants's own
    // real, measured layout -- see that struct's own top comment) --
    // objectToWorld from item.objectToWorld exactly like every other
    // arm here.
    case MaterialPushConstantLayout::PbrAnisotropic: {
      PbrAnisotropicPushConstants payload;
      std::copy(item.objectToWorld.begin(), item.objectToWorld.end(), std::begin(payload.objectToWorld));
      const auto& baseColorFactor = item.material->baseColorFactor();
      std::copy(baseColorFactor.begin(), baseColorFactor.end(), std::begin(payload.baseColorFactor));
      payload.metallicFactor = item.material->metallicFactor();
      payload.roughnessFactor = item.material->roughnessFactor();
      payload.anisotropyFactor = item.material->anisotropyFactor();
      payload.anisotropyRotation = item.material->anisotropyRotation();
      const auto& emissiveFactor = item.hasEmissiveOverride ? item.emissiveOverride : item.material->emissiveFactor();
      std::copy(emissiveFactor.begin(), emissiveFactor.end(), std::begin(payload.emissiveFactor));
      payload.alphaCutoff = item.material->alphaCutoff();
      cmd.pushConstant(&payload, sizeof(payload));
      break;
    }
    case MaterialPushConstantLayout::PbrTerrainSplat: {
      const auto* terrain = item.material->terrainSplat();
      ATLANTIS_CHECK(terrain != nullptr);
      PbrTerrainSplatPushConstants payload{};
      std::copy(item.objectToWorld.begin(), item.objectToWorld.end(), std::begin(payload.objectToWorld));
      std::copy(terrain->layerTiling.begin(), terrain->layerTiling.end(), std::begin(payload.layerTiling));
      payload.splatParams[0] = terrain->heightContrast;
      payload.splatParams[1] = terrain->macroStrength;
      payload.splatParams[2] = terrain->normalStrength;
      payload.splatParams[3] =
          item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 2.0f : 1.0f;
      const auto& baseColorFactor = item.material->baseColorFactor();
      std::copy(baseColorFactor.begin(), baseColorFactor.end(), std::begin(payload.baseColorFactor));
      payload.pbrFactors[0] = item.material->metallicFactor();
      payload.pbrFactors[1] = item.material->roughnessFactor();
      payload.pbrFactors[2] = terrain->meshUvTiling ? 1.0f : 0.0f;
      payload.pbrFactors[3] = 0.0f;
      cmd.pushConstant(&payload, sizeof(payload));
      break;
    }
    case MaterialPushConstantLayout::PbrTerrainSplatArray: {
      const auto* terrain = item.material->terrainSplatArray();
      ATLANTIS_CHECK(terrain != nullptr);
      PbrTerrainSplatArrayPushConstants payload{};
      std::copy(item.objectToWorld.begin(), item.objectToWorld.end(), std::begin(payload.objectToWorld));
      packTerrainTilingHalves(terrain->layerTiling, payload.layerTilingHalfPacked);
      payload.splatParams[0] = terrain->heightContrast;
      payload.splatParams[1] = terrain->macroStrength;
      payload.splatParams[2] = terrain->normalStrength;
      payload.splatParams[3] =
          item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 2.0f : 1.0f;
      payload.terrainFeatures[0] = terrain->antiTileStrength;
      payload.terrainFeatures[1] = terrain->slopeTriplanarStrength;
      payload.terrainFeatures[2] = terrain->slopeTriplanarThreshold;
      payload.terrainFeatures[3] = static_cast<float>(terrain->slopeLayerIndex);
      payload.pbrFactors[0] = item.material->metallicFactor();
      payload.pbrFactors[1] = item.material->roughnessFactor();
      payload.pbrFactors[2] = terrain->meshUvTiling ? 1.0f : 0.0f;
      payload.pbrFactors[3] = static_cast<float>(terrain->layerCount);
      cmd.pushConstant(&payload, sizeof(payload));
      break;
    }
  }
  cmd.drawIndexed(item.mesh->indexCount());
}

// Spec 0247 / ADR 0288 D4 & Spec 0251 / ADR 0291: binds shared material/environment/shadow/AO
// (and optional GPU skinning) state and issues one hardware-instanced draw.
template <DrawView view, class... AoBinding>
void drawInstancedBatch(rhi::CommandList& cmd, rhi::Pipeline& instancedPipeline, rhi::Buffer& instanceBuffer,
                        const DrawItem& item, std::uint32_t instanceCount, std::uint32_t firstInstance,
                        rhi::Buffer& cameraUniformBuffer, const EnvironmentLighting* environmentLighting,
                        rhi::ShadowMap& shadowMap, rhi::Sampler& shadowMapSampler, const LocalShadowInput* localShadow,
                        const rhi::Buffer* skinBuffer, rhi::Buffer* jointPaletteBuffer,
                        const AoBinding&... aoBinding) {
  static_assert(sizeof...(AoBinding) <= 1);
  const bool receivesLocalShadow = localShadow &&
      (view == DrawView::DeferredPassthrough ? item.material->isLitTextured() : item.localShadowPipeline != nullptr);
  cmd.bindPipeline(instancedPipeline);
  cmd.bindVertexBuffer(item.mesh->vertexBuffer());
  cmd.bindInstanceBuffer(instanceBuffer);
  if (skinBuffer != nullptr && jointPaletteBuffer != nullptr) {
    cmd.bindSecondaryVertexBuffer(*const_cast<rhi::Buffer*>(skinBuffer));
    cmd.bindStorageBuffer(*jointPaletteBuffer);
  }
  cmd.bindIndexBuffer(item.mesh->indexBuffer());
  cmd.bindUniformBuffer(cameraUniformBuffer);
  if (receivesLocalShadow)
    cmd.bindTexture(view == DrawView::DeferredPassthrough ? 2U : item.localShadowBinding, localShadow->atlas,
                    localShadow->sampler);
  if constexpr (sizeof...(AoBinding) != 0) {
    const auto& ao = (aoBinding, ...);
    if (ao.receiver.pipeline) {
      cmd.bindTexture(ao.receiver.binding, ao.input.visibility, ao.input.sampler);
    }
  }
  if (item.material->sampledTexture() != nullptr) {
    cmd.bindTexture(1, *item.material->sampledTexture(), *item.material->sampler());
  }
  switch (item.material->environmentBinding()) {
    case MaterialEnvironmentBinding::None:
      break;
    case MaterialEnvironmentBinding::Ibl:
      if (environmentLighting == nullptr) {
        ATLANTIS_CHECK_MSG(false, "an IBL Material requires frame-scoped EnvironmentLighting");
      } else {
        cmd.bindTexture(2, environmentLighting->prefilteredEnvironment, environmentLighting->environmentSampler);
        cmd.bindTexture(3, environmentLighting->dfgLut, environmentLighting->dfgSampler);
      }
      break;
  }
  if (item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrDirectLit ||
      item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplat ||
      item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplatArray) {
    const std::uint32_t shadowBinding =
        item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 4U : 2U;
    cmd.bindTexture(shadowBinding, shadowMap, shadowMapSampler);
  }
  if (const auto* terrain = item.material->terrainSplat()) {
    const std::uint32_t baseBinding =
        item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 5U : 3U;
    cmd.bindTexture(baseBinding + 0U, *terrain->macroTintMap, *item.material->sampler());
    cmd.bindTexture(baseBinding + 1U, *terrain->layerAlbedoHeightAtlas, *item.material->sampler());
    cmd.bindTexture(baseBinding + 2U, *terrain->layerNormalAtlas, *item.material->sampler());
    cmd.bindTexture(baseBinding + 3U, *terrain->layerArmAtlas, *item.material->sampler());
  }
  if (const auto* terrainArr = item.material->terrainSplatArray()) {
    const std::uint32_t baseBinding =
        item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 5U : 3U;
    cmd.bindTexture(baseBinding + 0U, *terrainArr->splatWeightMap1, *item.material->sampler());
    cmd.bindTexture(baseBinding + 1U, *terrainArr->macroTintMap, *item.material->sampler());
    cmd.bindTexture(baseBinding + 2U, *terrainArr->layerAlbedoHeightArray, *item.material->sampler());
    cmd.bindTexture(baseBinding + 3U, *terrainArr->layerNormalArray, *item.material->sampler());
    cmd.bindTexture(baseBinding + 4U, *terrainArr->layerArmArray, *item.material->sampler());
  }
  if (item.material->normalMapTexture() != nullptr) {
    std::uint32_t normalMapBinding = 0;
    if (item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrClearcoat ||
        item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrSheen ||
        item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrAnisotropic) {
      normalMapBinding = 4U;
    } else {
      normalMapBinding = item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 5U : 3U;
    }
    cmd.bindTexture(normalMapBinding, *item.material->normalMapTexture(), *item.material->sampler());
  }
  if (item.material->emissiveTexture() != nullptr) {
    std::uint32_t emissiveBinding = 0;
    if (item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrClearcoat ||
        item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrSheen ||
        item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrAnisotropic) {
      emissiveBinding = 4U;
    } else {
      emissiveBinding = item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 5U : 3U;
    }
    if (item.material->normalMapTexture() != nullptr) ++emissiveBinding;
    cmd.bindTexture(emissiveBinding, *item.material->emissiveTexture(), *item.material->sampler());
  }
  if (item.material->metallicRoughnessMap() || item.material->occlusionMap()) {
    auto binding = item.material->environmentBinding() == MaterialEnvironmentBinding::Ibl ? 6u : 4u;
    if (item.material->normalMapTexture()) ++binding;
    if (const auto* packed = item.material->metallicRoughnessMap())
      cmd.bindTexture(binding++, *packed, *item.material->sampler());
    if (const auto* occlusion = item.material->occlusionMap())
      cmd.bindTexture(binding, *occlusion, *item.material->sampler());
  }
  switch (item.material->pushConstantLayout()) {
    case MaterialPushConstantLayout::ObjectToWorldOnly:
      if (skinBuffer == nullptr && item.material->isLitTextured()) {
        // Spec 0289: instanced/lit_pbr declares the 128 B push-constant block (kInstancedWindEnabled = false).
        const std::array<std::byte, 128> zeroPush{};
        cmd.pushConstant(zeroPush.data(), zeroPush.size());
      }
      break;
    case MaterialPushConstantLayout::PbrDirectLit: {
      PbrPushConstants payload;
      std::copy(item.objectToWorld.begin(), item.objectToWorld.end(), std::begin(payload.objectToWorld));
      const auto& baseColorFactor = item.material->baseColorFactor();
      std::copy(baseColorFactor.begin(), baseColorFactor.end(), std::begin(payload.baseColorFactor));
      payload.metallicFactor = item.material->metallicFactor();
      payload.roughnessFactor = item.material->roughnessFactor();
      const auto& emissiveFactor = item.hasEmissiveOverride ? item.emissiveOverride : item.material->emissiveFactor();
      std::copy(emissiveFactor.begin(), emissiveFactor.end(), std::begin(payload.emissiveFactor));
      payload.alphaCutoff = item.material->alphaCutoff();
      payload.mirrorBackfaceNormal = item.material->mirrorBackfaceNormal() ? 1.0f : 0.0f;
      payload.windAmplitude = item.windAmplitude;
      payload.windHeightAnchor = item.windHeightAnchor;
      payload.windFrequency = item.windFrequency;
      cmd.pushConstant(&payload, sizeof(payload));
      break;
    }
    case MaterialPushConstantLayout::PbrClearcoat: {
      PbrClearcoatPushConstants payload;
      std::copy(item.objectToWorld.begin(), item.objectToWorld.end(), std::begin(payload.objectToWorld));
      const auto& baseColorFactor = item.material->baseColorFactor();
      std::copy(baseColorFactor.begin(), baseColorFactor.end(), std::begin(payload.baseColorFactor));
      payload.metallicFactor = item.material->metallicFactor();
      payload.roughnessFactor = item.material->roughnessFactor();
      payload.clearcoatFactor = item.material->clearcoatFactor();
      payload.clearcoatRoughness = item.material->clearcoatRoughness();
      const auto& emissiveFactor = item.hasEmissiveOverride ? item.emissiveOverride : item.material->emissiveFactor();
      std::copy(emissiveFactor.begin(), emissiveFactor.end(), std::begin(payload.emissiveFactor));
      payload.alphaCutoff = item.material->alphaCutoff();
      if (skinBuffer == nullptr) {
        std::array<std::byte, 128> padded{};
        std::memcpy(padded.data(), &payload, sizeof(payload));
        cmd.pushConstant(padded.data(), padded.size());
      } else {
        cmd.pushConstant(&payload, sizeof(payload));
      }
      break;
    }
    case MaterialPushConstantLayout::PbrSheen: {
      PbrSheenPushConstants payload;
      std::copy(item.objectToWorld.begin(), item.objectToWorld.end(), std::begin(payload.objectToWorld));
      const auto& baseColorFactor = item.material->baseColorFactor();
      std::copy(baseColorFactor.begin(), baseColorFactor.end(), std::begin(payload.baseColorFactor));
      payload.metallicFactor = item.material->metallicFactor();
      payload.roughnessFactor = item.material->roughnessFactor();
      const auto& sheenColor = item.material->sheenColor();
      std::copy(sheenColor.begin(), sheenColor.end(), std::begin(payload.sheenColor));
      payload.sheenRoughness = item.material->sheenRoughness();
      const auto& emissiveFactor = item.hasEmissiveOverride ? item.emissiveOverride : item.material->emissiveFactor();
      std::copy(emissiveFactor.begin(), emissiveFactor.end(), std::begin(payload.emissiveFactor));
      payload.alphaCutoff = item.material->alphaCutoff();
      cmd.pushConstant(&payload, sizeof(payload));
      break;
    }
    case MaterialPushConstantLayout::PbrAnisotropic: {
      PbrAnisotropicPushConstants payload;
      std::copy(item.objectToWorld.begin(), item.objectToWorld.end(), std::begin(payload.objectToWorld));
      const auto& baseColorFactor = item.material->baseColorFactor();
      std::copy(baseColorFactor.begin(), baseColorFactor.end(), std::begin(payload.baseColorFactor));
      payload.metallicFactor = item.material->metallicFactor();
      payload.roughnessFactor = item.material->roughnessFactor();
      payload.anisotropyFactor = item.material->anisotropyFactor();
      payload.anisotropyRotation = item.material->anisotropyRotation();
      const auto& emissiveFactor = item.hasEmissiveOverride ? item.emissiveOverride : item.material->emissiveFactor();
      std::copy(emissiveFactor.begin(), emissiveFactor.end(), std::begin(payload.emissiveFactor));
      payload.alphaCutoff = item.material->alphaCutoff();
      if (skinBuffer == nullptr) {
        std::array<std::byte, 128> padded{};
        std::memcpy(padded.data(), &payload, sizeof(payload));
        cmd.pushConstant(padded.data(), padded.size());
      } else {
        cmd.pushConstant(&payload, sizeof(payload));
      }
      break;
    }
    case MaterialPushConstantLayout::PbrTerrainSplat:
    case MaterialPushConstantLayout::PbrTerrainSplatArray:
      ATLANTIS_CHECK_MSG(false, "PbrTerrainSplat materials are never instanced or skinned");
      break;
  }
  cmd.drawIndexedInstanced(item.mesh->indexCount(), instanceCount, 0, 0, firstInstance);
}

}  // namespace

FrameEndStates Renderer::drawFrame(atlantis::rhi::CommandList& commandList, const FrameRenderParams& params) {
  auto& colorTarget = params.colorTarget;
  auto& depthTarget = params.depthTarget;
  auto& cameraUniformBuffer = params.cameraUniformBuffer;
  std::span<const DrawItem> drawItems = params.drawItems;
  const atlantis::rhi::ResourceState finalColorState = params.finalColorState;
  auto& hdrColorTarget = params.hdrColorTarget;
  auto& fullscreenTriangleVertexBuffer = params.fullscreenTriangleVertexBuffer;
  auto& fullscreenTriangleIndexBuffer = params.fullscreenTriangleIndexBuffer;
  auto& outputTransformPipeline = params.outputTransformPipeline;
  auto& outputTransformSampler = params.outputTransformSampler;
  const float outputTransformExposureCompensationEv = params.outputTransformExposureCompensationEv;
  const EnvironmentLighting* environmentLighting = params.environmentLighting;
  atlantis::rhi::Pipeline* skyPipeline = params.skyPipeline;
  atlantis::rhi::Pipeline* proceduralSkyPipeline = params.proceduralSkyPipeline;
  const DirectionalShadowCascadeInput* directionalCascades = params.directionalCascades;
  auto& shadowMap = directionalCascades ? directionalCascades->atlas : params.shadowMap;
  auto& shadowMapSampler = params.shadowMapSampler;
  auto& shadowCastPipeline = params.shadowCastPipeline;
  auto& shadowLightSpaceBuffer = params.shadowLightSpaceBuffer;
  std::span<const DrawItem> shadowCasterDrawItems = params.shadowCasterDrawItems;
  const auto& cameraWorldPosition = params.cameraWorldPosition;
  const BloomInput* bloom = params.bloom;
  const LocalShadowInput* localShadow = params.localShadow;
  const PlanarReflectionInput* planar = params.planar;
  const PlanarReflectionInput* meshPlanar =
      (planar != nullptr && planar->receiverPipeline != nullptr) ? planar : nullptr;
  const bool planarForWaterOnly = (planar != nullptr && planar->receiverPipeline == nullptr);
  const ShadowGradeOutput* shadowGrade = params.shadowGrade;
  const AmbientOcclusionInput* ambientOcclusion = params.ambientOcclusion;
  const TemporalAntialiasingInput* temporal = params.temporal;
  const ScreenSpaceDiffuseGiInput* diffuseGi = params.diffuseGi;
  const LookLutOutput* lookLut = params.lookLut;
  const DepthOfFieldInput* depthOfField = params.depthOfField;
  const DeferredFrameInput* opaqueProbe = params.deferred;
  const LensOutput* lens = params.lens;
  const InstancingInput* instancing = params.instancing;
  const SkinningInput* skinning = params.skinning;
  const bool blackSkyBackground = params.blackSkyBackground;
  const bool opaqueOnly = params.opaqueOnly;
  ATL_PROFILE_SCOPE("Renderer");
  // Plan 0031 (Spec 0031 Requirement 7): the one real gate for direct/
  // non-asset callers, which bypass cook/decode's own independent
  // check entirely.
  ATLANTIS_CHECK_MSG(std::isfinite(outputTransformExposureCompensationEv) &&
                          outputTransformExposureCompensationEv >= kExposureCompensationEvMin &&
                          outputTransformExposureCompensationEv <= kExposureCompensationEvMax,
                      "outputTransformExposureCompensationEv must be finite and within "
                      "[kExposureCompensationEvMin, kExposureCompensationEvMax]");
  const float exposureMultiplier = computeExposureMultiplier(outputTransformExposureCompensationEv);
  // Plan 0044 Milestone 2 (ADR-0092 / Plan P5): full BloomInput
  // validation. strength == 0 means off -- no bloom pass is declared.
  if (bloom != nullptr) {
    ATLANTIS_CHECK_MSG(std::isfinite(bloom->strength) && bloom->strength >= 0.0f && bloom->strength <= 1.0f,
                        "BloomInput::strength must be finite and in [0, 1]");
    ATLANTIS_CHECK_MSG(std::isfinite(bloom->threshold) && bloom->threshold >= 0.0f,
                        "BloomInput::threshold must be finite and >= 0");
    ATLANTIS_CHECK_MSG(std::all_of(bloom->pipelines.begin(), bloom->pipelines.end(),
                                    [](const atlantis::rhi::Pipeline* pipeline) { return pipeline != nullptr; }),
                        "BloomInput::pipelines must all be non-null");
    ATLANTIS_CHECK_MSG(bloom->targets.extent().width == hdrColorTarget.extent().width &&
                            bloom->targets.extent().height == hdrColorTarget.extent().height,
                        "BloomInput::targets' extent must equal the HdrColorTarget's extent");
  }
  const bool bloomOn = bloom != nullptr && bloom->strength > 0.0f;
  const ProjectedDecalsInput* projectedDecals =
      (params.projectedDecals != nullptr && !params.projectedDecals->batches.empty()) ? params.projectedDecals : nullptr;
  const WaterSurfacesInput* waterSurfaces =
      (params.waterSurfaces != nullptr && params.waterSurfaces->instanceCount > 0U) ? params.waterSurfaces : nullptr;
  const VfxRenderInput* vfxParticles =
      (!opaqueOnly && params.vfxParticles != nullptr && params.vfxParticles->hasVisibleParticles())
          ? params.vfxParticles
          : nullptr;
  FrameDrawStats drawStats{};
  std::uint32_t instanceCursor = 0;
  std::uint32_t skinCursor = 0;

  // Spec 0284 / ADR 0321 D1: pre-sort screen-coverage MeshLodGroup resolution.
  // Fast path skips all allocations and copies when lodCamera is unset or no item carries a lodGroup.
  std::vector<DrawItem> resolvedPrimaryStorage;
  std::vector<std::uint8_t> primaryLodCulledMask;
  std::vector<std::uint8_t> primarySelectedLod;
  std::vector<DrawItem> resolvedShadowStorage;
  std::vector<std::uint8_t> shadowLodCulledMask;
  if (params.lodCamera.has_value()) {
    const bool hasPrimaryLod = std::ranges::any_of(drawItems, [](const DrawItem& d) { return d.lodGroup != nullptr; });
    if (hasPrimaryLod) {
      resolvedPrimaryStorage.assign(drawItems.begin(), drawItems.end());
      primaryLodCulledMask.assign(drawItems.size(), 0U);
      primarySelectedLod.assign(drawItems.size(), kInvalidLodHysteresisSlot);
      for (std::size_t i = 0; i < resolvedPrimaryStorage.size(); ++i) {
        DrawItem& item = resolvedPrimaryStorage[i];
        if (item.lodGroup == nullptr || item.lodGroup->levelCount == 0U) continue;
        if (params.primaryFrustumClip.has_value() && !overlapsViewFrustum(*params.primaryFrustumClip, item)) {
          continue;
        }
        const LodSelectionResult sel =
            selectMeshLod(*item.lodGroup, item.mesh->localBounds(), item.objectToWorld, *params.lodCamera,
                          item.lodHysteresisSlot, /*isShadow=*/false);
        if (sel.culled) {
          primaryLodCulledMask[i] = 1U;
          continue;
        }
        if (sel.mesh != nullptr) {
          if (item.skinBuffer != nullptr) {
            if (sel.skinBuffer != nullptr) {
              item.mesh = sel.mesh;
              item.skinBuffer = sel.skinBuffer;
              primarySelectedLod[i] = sel.lodIndex;
            } else {
              // Defensively keep LOD0 mesh+skinBuffer when a skinned item lacks a matching skin buffer for this level.
              primarySelectedLod[i] = 0U;
            }
          } else {
            item.mesh = sel.mesh;
            primarySelectedLod[i] = sel.lodIndex;
          }
        }
      }
      drawItems = resolvedPrimaryStorage;
    }

    const bool hasShadowLod =
        std::ranges::any_of(shadowCasterDrawItems, [](const DrawItem& d) { return d.lodGroup != nullptr; });
    if (hasShadowLod) {
      resolvedShadowStorage.assign(shadowCasterDrawItems.begin(), shadowCasterDrawItems.end());
      shadowLodCulledMask.assign(shadowCasterDrawItems.size(), 0U);
      for (std::size_t i = 0; i < resolvedShadowStorage.size(); ++i) {
        DrawItem& item = resolvedShadowStorage[i];
        if (item.lodGroup == nullptr || item.lodGroup->levelCount == 0U || isBlended(item)) continue;
        const LodSelectionResult sel =
            selectMeshLod(*item.lodGroup, item.mesh->localBounds(), item.objectToWorld, *params.lodCamera,
                          /*hysteresisSlot=*/nullptr, /*isShadow=*/true);
        if (sel.culled) {
          shadowLodCulledMask[i] = 1U;
          continue;
        }
        if (sel.mesh != nullptr) {
          if (item.skinBuffer != nullptr) {
            if (sel.skinBuffer != nullptr) {
              item.mesh = sel.mesh;
              item.skinBuffer = sel.skinBuffer;
            }
          } else {
            item.mesh = sel.mesh;
          }
        }
      }
      shadowCasterDrawItems = resolvedShadowStorage;
    }
  }

  const bool windActive = params.wind.has_value() && params.wind->active();
  const auto* probeGiInput = (!opaqueProbe ? params.forwardProbeWorldGi : nullptr);
  const std::span<rhi::Pipeline* const> probeGiPipes =
      (!opaqueProbe ? params.forwardProbeGiPipelines : std::span<rhi::Pipeline* const>{});
  std::vector<std::uint32_t> drawOrder =
      drawOrderFor(drawItems, cameraWorldPosition, params.primaryFrustumClip, localShadow, meshPlanar, ambientOcclusion,
                   diffuseGi, opaqueProbe, instancing, skinning, probeGiInput, probeGiPipes, primaryLodCulledMask,
                   primarySelectedLod, drawStats);
  std::vector<std::uint32_t> shadowOrder;
  std::array<CascadeCasterBatch, 4> cascadeBatches{};
  if (directionalCascades) {
    cascadeBatches = buildDirectionalCascadeBatches(*directionalCascades, shadowCasterDrawItems, shadowLodCulledMask,
                                                    instancing, skinning, windActive, drawStats);
  } else {
    shadowOrder = shadowCasterOrderFor(shadowCasterDrawItems, params.shadowFrustumClip, shadowLodCulledMask,
                                       shadowCastPipeline, instancing, skinning, drawStats);
  }

  atlantis::render_graph::RenderGraphBuilder builder;
  // Plan 0024 Milestone 5 (ADR-0068 D-1/D-3): the existing single "draw"
  // pass now writes hdrResource (the scene-referred linear HDR
  // intermediate) instead of the caller's final colorTarget directly --
  // its own DrawItem loop below is otherwise byte-for-byte unchanged. A
  // new "output_transform" pass reads hdrResource (ShaderRead) and
  // writes finalColorResource -- the caller's real, final colorTarget.
  // Plan 0027 Milestone 9 (ADR-0072 D-1/P6): a new "shadow" pass writes
  // shadowMapResource; "draw" also reads it (ShaderRead) -- the same
  // write-then-read pattern hdrResource already proves. compile()'s own
  // dependency-driven topological sort (not declaration order) is what
  // structurally guarantees "shadow" executes before "draw" here, the
  // same mechanism that already orders "draw" before "output_transform"
  // below. Every pass is still declared, compiled, and executed by this
  // same, single builder/compile()/execute() call -- no second
  // CommandList, no ad hoc submit; Renderer still never calls
  // Device::submit()/Presentation::present() itself.
  const auto hdrResource = builder.declareResource("hdr_color");
  const auto depthResource = builder.declareResource("depth");
  const auto finalColorResource = builder.declareResource("final_color");
  const auto shadowMapResource = builder.declareResource("shadow_map");

  // Spec 0330 / ADR 0364: RenderGraph transient full-res RGBA16F pool tracking and late pointer resolution.
  const bool useHdrPool = !params.transientHdrPool.empty();
  struct TransientHdrCandidate {
    std::size_t resourceIndex = 0;
    std::optional<std::size_t> inPlaceOfResourceIndex;
    rhi::HdrColorTarget* fallbackTarget = nullptr;
  };
  std::vector<TransientHdrCandidate> transientHdrCandidates;
  std::vector<rhi::HdrColorTarget*> resolvedHdrTargets;
  const auto resolveHdr = [&resolvedHdrTargets](std::size_t resIdx,
                                                const rhi::HdrColorTarget* fallback) -> const rhi::HdrColorTarget& {
    if (resIdx < resolvedHdrTargets.size() && resolvedHdrTargets[resIdx] != nullptr) {
      return *resolvedHdrTargets[resIdx];
    }
    return *fallback;
  };

  const auto shadowPass = builder.declarePass("shadow");
  builder.writes(shadowPass, shadowMapResource, atlantis::rhi::ResourceState::DepthAttachmentReadWrite);
  const auto& frameWind = params.wind;
  builder.setExecute(shadowPass, [directionalCascades, &shadowCastPipeline, &shadowLightSpaceBuffer,
                                  shadowCasterDrawItems, &shadowOrder, &cascadeBatches, instancing, &instanceCursor,
                                  skinning, &skinCursor, &frameWind, &drawStats](atlantis::rhi::CommandList& cmd) {
    if (directionalCascades) {
      drawStats.shadowPassDrawCalls +=
          drawDirectionalCascades(*directionalCascades, shadowCasterDrawItems, cascadeBatches, instancing,
                                  instanceCursor, skinning, skinCursor, frameWind, cmd);
      return;
    }
    if (shadowOrder.empty()) {
      cmd.bindPipeline(shadowCastPipeline);
      cmd.bindUniformBuffer(shadowLightSpaceBuffer);
      return;
    }
    const rhi::Pipeline* boundShadow = nullptr;
    std::size_t cursor = 0;
    while (cursor < shadowOrder.size()) {
      const std::uint32_t index = shadowOrder[cursor];
      const DrawItem& item = shadowCasterDrawItems[index];
      if (item.skinBuffer != nullptr && skinning && skinning->shadowCastPipeline && skinning->jointPaletteBuffer) {
        std::size_t runEnd = cursor + 1;
        while (runEnd < shadowOrder.size() &&
               shadowCasterDrawItems[shadowOrder[runEnd]].mesh == item.mesh &&
               shadowCasterDrawItems[shadowOrder[runEnd]].skinBuffer == item.skinBuffer) {
          ++runEnd;
        }
        const std::span<const std::uint32_t> run{shadowOrder.data() + cursor, runEnd - cursor};
        if (const auto firstInstance = writeSkinnedInstances(skinning, skinCursor, shadowCasterDrawItems, run)) {
          if (boundShadow != skinning->shadowCastPipeline) {
            cmd.bindPipeline(*skinning->shadowCastPipeline);
            cmd.bindUniformBuffer(shadowLightSpaceBuffer);
            cmd.bindStorageBuffer(*skinning->jointPaletteBuffer);
            boundShadow = skinning->shadowCastPipeline;
          }
          cmd.bindVertexBuffer(item.mesh->vertexBuffer());
          cmd.bindSecondaryVertexBuffer(*const_cast<rhi::Buffer*>(item.skinBuffer));
          cmd.bindInstanceBuffer(*skinning->instanceBuffer);
          cmd.bindIndexBuffer(item.mesh->indexBuffer());
          cmd.drawIndexedInstanced(item.mesh->indexCount(), static_cast<std::uint32_t>(run.size()), 0, 0,
                                   *firstInstance);
          ++drawStats.shadowPassDrawCalls;
          cursor = runEnd;
          continue;
        }
      }
      if (item.skinBuffer == nullptr && instancing && instancing->shadowCastPipeline) {
        std::size_t runEnd = cursor + 1;
        while (runEnd < shadowOrder.size() && shadowCasterDrawItems[shadowOrder[runEnd]].mesh == item.mesh &&
               shadowCasterDrawItems[shadowOrder[runEnd]].skinBuffer == nullptr) {
          ++runEnd;
        }
        const std::span<const std::uint32_t> run{shadowOrder.data() + cursor, runEnd - cursor};
        if (const auto firstInstance = writeInstanceMatrices(instancing, instanceCursor, shadowCasterDrawItems, run)) {
          if (boundShadow != instancing->shadowCastPipeline) {
            cmd.bindPipeline(*instancing->shadowCastPipeline);
            cmd.bindUniformBuffer(shadowLightSpaceBuffer);
            boundShadow = instancing->shadowCastPipeline;
          }
          cmd.bindVertexBuffer(item.mesh->vertexBuffer());
          cmd.bindInstanceBuffer(*instancing->instanceBuffer);
          cmd.bindIndexBuffer(item.mesh->indexBuffer());
          cmd.drawIndexedInstanced(item.mesh->indexCount(), static_cast<std::uint32_t>(run.size()), 0, 0,
                                   *firstInstance);
          ++drawStats.shadowPassDrawCalls;
          cursor = runEnd;
          continue;
        }
      }
      if (boundShadow != &shadowCastPipeline) {
        cmd.bindPipeline(shadowCastPipeline);
        cmd.bindUniformBuffer(shadowLightSpaceBuffer);
        boundShadow = &shadowCastPipeline;
      }
      cmd.bindVertexBuffer(item.mesh->vertexBuffer());
      cmd.bindIndexBuffer(item.mesh->indexBuffer());
      cmd.pushConstant(item.objectToWorld.data(), item.objectToWorld.size() * sizeof(float));
      cmd.drawIndexed(item.mesh->indexCount());
      ++drawStats.shadowPassDrawCalls;
      ++cursor;
    }
  });

  const auto drawPass = builder.declarePass(opaqueProbe ? "OpaqueRecords" : "draw");
  if (!opaqueProbe)
    builder.writes(drawPass, hdrResource, atlantis::rhi::ResourceState::ColorAttachmentOutput);
  auto aoConsumer = drawPass;
  builder.writes(drawPass, depthResource, atlantis::rhi::ResourceState::DepthAttachmentReadWrite);
  builder.reads(drawPass, shadowMapResource, atlantis::rhi::ResourceState::ShaderRead);
  std::size_t bloomResourceBase = 4;
  std::optional<render_graph::ResourceHandle> opaqueProbeAtlas;
  if (localShadow) {
    const auto atlas = builder.declareResource("point_shadow_atlas");
    opaqueProbeAtlas = atlas;
    const auto pass = builder.declarePass("point_shadow");
    builder.writes(pass, atlas, rhi::ResourceState::DepthAttachmentReadWrite);
    builder.reads(drawPass, atlas, rhi::ResourceState::ShaderRead);
    builder.setExecute(pass, [localShadow](rhi::CommandList& cmd) { drawLocalShadow(*localShadow, cmd); });
    ++bloomResourceBase;
  }
  // Spec 0341 / ADR 0375: optional GPU compute-culled foliage scatter (0 cost when disabled).
  const DeferredFoliageScatterInput* foliageScatter =
      (opaqueProbe && opaqueProbe->foliageScatter != nullptr) ? opaqueProbe->foliageScatter : params.foliageScatter;
  const bool runFoliageScatter =
      foliageScatter != nullptr && foliageScatter->dispatchGroupsX > 0U && foliageScatter->dispatchGroupsY > 0U &&
      (opaqueProbe != nullptr || (foliageScatter->forwardPipeline != nullptr && diffuseGi == nullptr));
  const std::size_t foliageResourceBase = bloomResourceBase;
  if (runFoliageScatter) {
    const auto foliageIndirectResetRes = builder.declareResource("foliage_indirect_reset");
    const auto foliageInstancesRes = builder.declareResource("foliage_instances");
    const auto foliageIndirectRes = builder.declareResource("foliage_indirect");

    const auto foliageResetPass = builder.declarePass("foliage_indirect_reset");
    builder.writes(foliageResetPass, foliageIndirectResetRes, rhi::ResourceState::TransferDestination);
    builder.setExecute(foliageResetPass, [foliageScatter](rhi::CommandList& cmd) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "Foliage indirect reset");
#endif
      cmd.fillBuffer(foliageScatter->indirectBuffer, 0U, sizeof(FoliageDrawIndexedIndirectCommand), 0U);
    });

    const auto foliageCullPass = builder.declarePass("foliage_scatter_cull");
    builder.reads(foliageCullPass, foliageIndirectResetRes);
    builder.writes(foliageCullPass, foliageInstancesRes, rhi::ResourceState::ComputeShaderWrite);
    builder.writes(foliageCullPass, foliageIndirectRes, rhi::ResourceState::ComputeShaderWrite);
    builder.setExecute(foliageCullPass, [foliageScatter](rhi::CommandList& cmd) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "Foliage scatter cull");
#endif
      cmd.bindComputePipeline(foliageScatter->cullPipeline);
      cmd.bindComputeUniformBuffer(0U, foliageScatter->fieldUniformBuffer);
      cmd.bindComputeTexture(1U, foliageScatter->heightMaskMap, foliageScatter->linearSampler);
      cmd.bindComputeTexture(2U, foliageScatter->densityMap, foliageScatter->linearSampler);
      cmd.bindComputeTexture(3U, foliageScatter->groundAlbedoMap, foliageScatter->linearSampler);
      cmd.bindComputeStorageBuffer(4U, foliageScatter->instanceBuffer);
      cmd.bindComputeStorageBuffer(5U, foliageScatter->indirectBuffer);
      cmd.dispatch(foliageScatter->dispatchGroupsX, foliageScatter->dispatchGroupsY, 1U);
    });

    builder.reads(drawPass, foliageInstancesRes, rhi::ResourceState::VertexStorageRead);
    builder.reads(drawPass, foliageIndirectRes, rhi::ResourceState::IndirectArgumentRead);
    bloomResourceBase += 3U;
  }
  const std::size_t opaqueProbeResourceBase = bloomResourceBase;
  std::array<render_graph::ResourceHandle, 3> deferredRecords{};
  std::optional<render_graph::PassHandle> deferredResolvePass;
  std::optional<std::size_t> terrainBaseBlendResourceIndex;
  std::optional<std::size_t> pbrDecalsResourceBase;
  std::size_t resolvedSurfaceRecordIdx = opaqueProbeResourceBase + 0U;
  std::size_t resolvedShadingRecordIdx = opaqueProbeResourceBase + 1U;
  const DeferredPbrDecalsInput* deferredPbrDecals =
      (opaqueProbe != nullptr && opaqueProbe->pbrDecals != nullptr && !opaqueProbe->pbrDecals->batches.empty())
          ? opaqueProbe->pbrDecals
          : nullptr;
  if (opaqueProbe) {
    const auto resolve = builder.declarePass("DeferredResolve");
    deferredResolvePass = resolve;
    if (!opaqueProbe->aoReceivers.empty()) aoConsumer = resolve;
    const std::array names{"opaque_surface", "opaque_shading", "opaque_payload"};
    for (std::size_t index = 0; index < names.size(); ++index) {
      const auto resource = builder.declareResource(names[index]);
      builder.writes(drawPass, resource, rhi::ResourceState::ColorAttachmentOutput);
      deferredRecords[index] = resource;
      transientHdrCandidates.push_back({opaqueProbeResourceBase + index, std::nullopt, opaqueProbe->records[index]});
    }
    bloomResourceBase += names.size();

    if (opaqueProbe->terrainBaseBlend != nullptr) {
      const std::size_t blendedIdx = bloomResourceBase++;
      terrainBaseBlendResourceIndex = blendedIdx;
      resolvedSurfaceRecordIdx = blendedIdx;
      const auto blendedSurface = builder.declareResource("opaque_surface_blended");
      const auto blendPass = builder.declarePass("TerrainBaseBlend");
      // Untagged ordering edge onto opaque_surface enables in-place AttachmentLoad::Load + AlphaBlend.
      builder.reads(blendPass, deferredRecords[0]);
      builder.reads(blendPass, depthResource, rhi::ResourceState::ShaderRead);
      builder.reads(blendPass, deferredRecords[1], rhi::ResourceState::ShaderRead);
      builder.reads(blendPass, deferredRecords[2], rhi::ResourceState::ShaderRead);
      builder.writes(blendPass, blendedSurface, rhi::ResourceState::ColorAttachmentOutput);
      const auto* tb = opaqueProbe->terrainBaseBlend;
      builder.setExecute(blendPass, [&, tb, opaqueProbeResourceBase](rhi::CommandList& cmd) {
        cmd.bindPipeline(tb->pipeline);
        cmd.bindUniformBuffer(cameraUniformBuffer);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        cmd.bindDepthTexture(1, depthTarget, opaqueProbe->recordSampler);
        cmd.bindTexture(2, resolveHdr(opaqueProbeResourceBase + 2U, opaqueProbe->records[2]), opaqueProbe->recordSampler);
        cmd.bindTexture(3, resolveHdr(opaqueProbeResourceBase + 1U, opaqueProbe->records[1]), opaqueProbe->recordSampler);
        cmd.bindTexture(4, tb->heightMap, tb->linearSampler);
        cmd.bindTexture(5, tb->albedoMap, tb->linearSampler);
        cmd.pushConstant(&tb->constants, sizeof(tb->constants));
        cmd.drawIndexed(3);
      });
      transientHdrCandidates.push_back({blendedIdx, opaqueProbeResourceBase + 0U, opaqueProbe->records[0]});
      deferredRecords[0] = blendedSurface;
    }

    if (deferredPbrDecals != nullptr) {
      ATLANTIS_CHECK_MSG(depthTarget.isSampleable(), "DeferredDecalsAccum requires a sampleable main depthTarget");
      const std::size_t base = bloomResourceBase;
      pbrDecalsResourceBase = base;
      bloomResourceBase += 5U;

      const auto dbufAlbedo = builder.declareResource("pbr_decal_dbuf_albedo");
      const auto dbufNormal = builder.declareResource("pbr_decal_dbuf_normal");
      const auto dbufRma = builder.declareResource("pbr_decal_dbuf_rma");
      const auto surfaceDecaled = builder.declareResource("opaque_surface_decaled");
      const auto shadingDecaled = builder.declareResource("opaque_shading_decaled");

      // 1) Accumulate premultiplied Albedo / WorldNormal / RMA into 3-MRT DBuffer (uniform PremultipliedAlpha).
      const auto accumPass = builder.declarePass("DeferredDecalsAccum");
      builder.reads(accumPass, depthResource, rhi::ResourceState::ShaderRead);
      builder.reads(accumPass, deferredRecords[1], rhi::ResourceState::ShaderRead);
      builder.reads(accumPass, deferredRecords[2], rhi::ResourceState::ShaderRead);
      builder.writes(accumPass, dbufAlbedo, rhi::ResourceState::ColorAttachmentOutput);
      builder.writes(accumPass, dbufNormal, rhi::ResourceState::ColorAttachmentOutput);
      builder.writes(accumPass, dbufRma, rhi::ResourceState::ColorAttachmentOutput);
      builder.setExecute(accumPass, [&, deferredPbrDecals, opaqueProbeResourceBase,
                                     prevShadingIdx = resolvedShadingRecordIdx](rhi::CommandList& cmd) {
        drawStats.mainPassDrawCalls += recordDeferredPbrDecals(
            cmd, cameraUniformBuffer, depthTarget,
            resolveHdr(prevShadingIdx, opaqueProbe->records[1]),
            resolveHdr(opaqueProbeResourceBase + 2U, opaqueProbe->records[2]),
            *deferredPbrDecals);
      });

      // 2) Composite dbufAlbedo in-place onto records[0] (PremultipliedAlphaRgbOnly preserves mesh AO).
      const auto applySurfacePass = builder.declarePass("DeferredDecalsApplySurface");
      builder.reads(applySurfacePass, deferredRecords[0]);
      builder.reads(applySurfacePass, dbufAlbedo, rhi::ResourceState::ShaderRead);
      builder.writes(applySurfacePass, surfaceDecaled, rhi::ResourceState::ColorAttachmentOutput);
      builder.setExecute(applySurfacePass, [&, deferredPbrDecals, base](rhi::CommandList& cmd) {
        cmd.bindPipeline(deferredPbrDecals->applySurfacePipeline);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        cmd.bindTexture(0, resolveHdr(base + 0U, deferredPbrDecals->dbufferTargets[0]), deferredPbrDecals->gbufferSampler);
        cmd.drawIndexed(3);
      });

      // 3) Merge dbufNormal + dbufRma with records[1] into shadingDecaled (aliases dead dbufAlbedo via ordering edge).
      const auto applyShadingPass = builder.declarePass("DeferredDecalsApplyShading");
      builder.reads(applyShadingPass, surfaceDecaled);
      builder.reads(applyShadingPass, deferredRecords[1], rhi::ResourceState::ShaderRead);
      builder.reads(applyShadingPass, dbufNormal, rhi::ResourceState::ShaderRead);
      builder.reads(applyShadingPass, dbufRma, rhi::ResourceState::ShaderRead);
      builder.writes(applyShadingPass, shadingDecaled, rhi::ResourceState::ColorAttachmentOutput);
      builder.setExecute(applyShadingPass, [&, deferredPbrDecals, base,
                                            prevShadingIdx = resolvedShadingRecordIdx](rhi::CommandList& cmd) {
        cmd.bindPipeline(deferredPbrDecals->applyShadingPipeline);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        cmd.bindTexture(0, resolveHdr(prevShadingIdx, opaqueProbe->records[1]), deferredPbrDecals->gbufferSampler);
        cmd.bindTexture(1, resolveHdr(base + 1U, deferredPbrDecals->dbufferTargets[1]), deferredPbrDecals->gbufferSampler);
        cmd.bindTexture(2, resolveHdr(base + 2U, deferredPbrDecals->dbufferTargets[2]), deferredPbrDecals->gbufferSampler);
        cmd.drawIndexed(3);
      });

      transientHdrCandidates.push_back({base + 0U, std::nullopt, deferredPbrDecals->dbufferTargets[0]});
      transientHdrCandidates.push_back({base + 1U, std::nullopt, deferredPbrDecals->dbufferTargets[1]});
      transientHdrCandidates.push_back({base + 2U, std::nullopt, deferredPbrDecals->dbufferTargets[2]});
      transientHdrCandidates.push_back({base + 3U, resolvedSurfaceRecordIdx, opaqueProbe->records[0]});
      transientHdrCandidates.push_back({base + 4U, std::nullopt, deferredPbrDecals->dbufferTargets[0]});

      deferredRecords[0] = surfaceDecaled;
      deferredRecords[1] = shadingDecaled;
      resolvedSurfaceRecordIdx = base + 3U;
      resolvedShadingRecordIdx = base + 4U;
    }

    for (std::size_t index = 0; index < deferredRecords.size(); ++index) {
      builder.reads(resolve, deferredRecords[index], rhi::ResourceState::ShaderRead);
    }
    builder.reads(resolve, depthResource, rhi::ResourceState::ShaderRead);
    builder.reads(resolve, shadowMapResource, rhi::ResourceState::ShaderRead);
    if (opaqueProbeAtlas) builder.reads(resolve, *opaqueProbeAtlas, rhi::ResourceState::ShaderRead);
    builder.writes(resolve, hdrResource, rhi::ResourceState::ColorAttachmentOutput);
    builder.setExecute(resolve, [&, opaqueProbeResourceBase, resolvedSurfaceRecordIdx,
                                 resolvedShadingRecordIdx](rhi::CommandList& cmd) {
      const std::array<const rhi::HdrColorTarget*, 3> resolvedRecs{
          &resolveHdr(resolvedSurfaceRecordIdx, opaqueProbe->records[0]),
          &resolveHdr(resolvedShadingRecordIdx, opaqueProbe->records[1]),
          &resolveHdr(opaqueProbeResourceBase + 2U, opaqueProbe->records[2]),
      };
      resolveOpaqueMaterials(cmd, *opaqueProbe, cameraUniformBuffer, depthTarget, shadowMap,
                             shadowMapSampler, localShadow, environmentLighting,
                             fullscreenTriangleVertexBuffer, fullscreenTriangleIndexBuffer,
                             opaqueProbe->aoReceivers.empty() ? nullptr : ambientOcclusion, blackSkyBackground,
                             &resolvedRecs);
    });
  }
  const bool runMotionVectors =
      opaqueProbe && opaqueProbe->motionVectors != nullptr && !opaqueProbe->motionVectors->draws.empty();
  const std::size_t motionResourceIndex = bloomResourceBase;
  std::optional<render_graph::ResourceHandle> motionVectorsRes;
  if (runMotionVectors) {
    const auto mvRes = builder.declareResource("motion_vectors");
    const auto mvPass = builder.declarePass("DynamicMotionVectors");
    builder.reads(mvPass, depthResource, rhi::ResourceState::DepthAttachmentReadOnly);
    builder.writes(mvPass, mvRes, rhi::ResourceState::ColorAttachmentOutput);
    builder.setExecute(mvPass, [motion = opaqueProbe->motionVectors](rhi::CommandList& cmd) {
      recordMotionVectors(cmd, *motion);
    });
    motionVectorsRes = mvRes;
    ++bloomResourceBase;
  }
  const std::size_t reflectionResourceBase = bloomResourceBase;
  std::optional<render_graph::ResourceHandle> deferredBlendReflection;
  std::optional<render_graph::ResourceHandle> forwardPlanarReflection;
  std::optional<render_graph::ResourceHandle> waterPlanarReflection;
  const bool schedulePlanarPass = (meshPlanar != nullptr) || (planarForWaterOnly && waterSurfaces != nullptr);
  if (schedulePlanarPass) {
    const auto reflectionColor = builder.declareResource("planar_reflection_hdr");
    const auto reflectionDepth = builder.declareResource("planar_reflection_depth");
    const auto pass = builder.declarePass("planar_reflection");
    builder.reads(pass, shadowMapResource, rhi::ResourceState::ShaderRead);
    builder.writes(pass, reflectionColor, rhi::ResourceState::ColorAttachmentOutput);
    builder.writes(pass, reflectionDepth, rhi::ResourceState::DepthAttachmentReadWrite);
    if (planarForWaterOnly) {
      waterPlanarReflection = reflectionColor;
    } else if (opaqueProbe) {
      ATLANTIS_CHECK_MSG(opaqueProbe->blendTarget, "a planar pane needs a Deferred Blend continuation");
      deferredBlendReflection = reflectionColor;
    } else {
      builder.reads(drawPass, reflectionColor, rhi::ResourceState::ShaderRead);
      forwardPlanarReflection = reflectionColor;
    }
    builder.setExecute(pass, [planar, environmentLighting, &shadowMap, &shadowMapSampler](rhi::CommandList& cmd) {
      for (const auto& item : planar->reflectedItems) {
        drawOne<DrawView::Reflected>(cmd, item, planar->reflectedCamera, environmentLighting, shadowMap,
                                    shadowMapSampler, nullptr, nullptr, nullptr);
      }
    });
    bloomResourceBase += 2;
  }
  const std::size_t aoResourceBase = bloomResourceBase;
  std::optional<render_graph::ResourceHandle> deferredGiVisibility;
  if (ambientOcclusion) {
    const auto& ao = *ambientOcclusion;
    const auto aoDepth = ao.depth ? builder.declareResource("ao_camera_depth") : depthResource;
    const auto aoHalf = builder.declareResource("ao_half_visibility");
    const auto aoVisibility = builder.declareResource("ao_visibility");
    if (opaqueProbe && (opaqueProbe->diffuseGi || opaqueProbe->specularGi)) deferredGiVisibility = aoVisibility;
    if (ao.depth) {
      const auto prepass = builder.declarePass("ao_camera_depth");
      builder.writes(prepass, aoDepth, rhi::ResourceState::DepthAttachmentReadWrite);
      builder.setExecute(prepass, [&ao, &cameraUniformBuffer, drawItems](rhi::CommandList& cmd) {
        cmd.bindPipeline(*ao.cameraDepth);
        cmd.bindUniformBuffer(cameraUniformBuffer);
        for (const auto index : ao.depthCasters) {
          const auto& item = drawItems[index];
          cmd.bindVertexBuffer(item.mesh->vertexBuffer());
          cmd.bindIndexBuffer(item.mesh->indexBuffer());
          cmd.pushConstant(item.objectToWorld.data(), sizeof(item.objectToWorld));
          cmd.drawIndexed(item.mesh->indexCount());
        }
      });
    }

    const auto evaluate = builder.declarePass("ao_evaluate");
    const auto resolve = builder.declarePass("ao_resolve");
    std::optional<render_graph::ResourceHandle> aoPrevHistory;
    if (ao.deferredFullRes && ao.previousVisibility) {
      aoPrevHistory = builder.declareResource("ao_history_previous");
    }
    builder.reads(evaluate, aoDepth, rhi::ResourceState::ShaderRead);
    if (ao.deferredFullRes && opaqueProbe) {
      builder.reads(evaluate, deferredRecords[1], rhi::ResourceState::ShaderRead);
    }
    builder.writes(evaluate, aoHalf, rhi::ResourceState::ColorAttachmentOutput);
    builder.reads(resolve, aoDepth, rhi::ResourceState::ShaderRead);
    builder.reads(resolve, aoHalf, rhi::ResourceState::ShaderRead);
    if (aoPrevHistory) {
      builder.reads(resolve, *aoPrevHistory, rhi::ResourceState::ShaderRead);
    }
    if (ao.deferredFullRes && motionVectorsRes) {
      builder.reads(resolve, *motionVectorsRes, rhi::ResourceState::ShaderRead);
    }
    builder.writes(resolve, aoVisibility, rhi::ResourceState::ColorAttachmentOutput);
    builder.reads(aoConsumer, aoVisibility, rhi::ResourceState::ShaderRead);
    const auto drawAo = [&ao, &depthTarget, &cameraUniformBuffer, opaqueProbe, resolvedShadingRecordIdx, &resolveHdr,
                         runMotionVectors, &fullscreenTriangleVertexBuffer,
                         &fullscreenTriangleIndexBuffer](rhi::CommandList& cmd, bool resolving) {
      cmd.bindPipeline(resolving ? ao.resolve : ao.evaluate);
      cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
      cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
      if (ao.deferredFullRes && opaqueProbe) {
        if (resolving) {
          if (ao.depth) cmd.bindTexture(0, *ao.depth, ao.sampler);
          else cmd.bindDepthTexture(0, depthTarget, ao.sampler);
          cmd.bindTexture(1, ao.halfVisibility, ao.sampler);
          auto& lin = ao.linearSampler ? *ao.linearSampler : ao.sampler;
          cmd.bindTexture(2, ao.previousVisibility ? *ao.previousVisibility : ao.halfVisibility, lin);
          if (runMotionVectors) {
            cmd.bindTexture(3, opaqueProbe->motionVectors->target, ao.sampler);
          } else {
            cmd.bindTexture(3, ao.halfVisibility, ao.sampler);
          }
        } else {
          cmd.bindUniformBuffer(cameraUniformBuffer);
          if (ao.depth) cmd.bindTexture(1, *ao.depth, ao.sampler);
          else cmd.bindDepthTexture(1, depthTarget, ao.sampler);
          cmd.bindTexture(2, resolveHdr(resolvedShadingRecordIdx, opaqueProbe->records[1]),
                          opaqueProbe->recordSampler);
        }
        cmd.pushConstant(&ao.deferredConstants, sizeof(ao.deferredConstants));
      } else {
        if (ao.depth) cmd.bindTexture(0, *ao.depth, ao.sampler);
        else cmd.bindDepthTexture(0, depthTarget, ao.sampler);
        if (resolving) cmd.bindTexture(1, ao.halfVisibility, ao.sampler);
        cmd.pushConstant(&ao.constants, sizeof(ao.constants));
      }
      cmd.drawIndexed(3);
    };
    builder.setExecute(evaluate, [drawAo](rhi::CommandList& cmd) { drawAo(cmd, false); });
    builder.setExecute(resolve, [drawAo](rhi::CommandList& cmd) { drawAo(cmd, true); });
    bloomResourceBase += (ao.depth ? 3 : 2) + (aoPrevHistory ? 1 : 0);
  }
  const DeferredProbeWorldGiInput* activeProbeWorldGi =
      (opaqueProbe && opaqueProbe->probeWorldGi) ? opaqueProbe->probeWorldGi
                                                 : (!opaqueProbe ? params.forwardProbeWorldGi : nullptr);
  const std::span<rhi::Pipeline* const> activeProbeGiPipelines =
      (opaqueProbe && opaqueProbe->probeWorldGi) ? opaqueProbe->blendGiPipelines
                                                 : (!opaqueProbe ? params.forwardProbeGiPipelines
                                                                 : std::span<rhi::Pipeline* const>{});
  const auto recordScene = [&cameraUniformBuffer, drawItems, &drawOrder,
                                environmentLighting, skyPipeline, proceduralSkyPipeline, blackSkyBackground,
                                &fullscreenTriangleVertexBuffer,
                                &fullscreenTriangleIndexBuffer, &shadowMap,
                                &shadowMapSampler, localShadow, meshPlanar, ambientOcclusion, diffuseGi, instancing,
                                &instanceCursor, skinning, &skinCursor, &drawStats,
                                activeProbeWorldGi, activeProbeGiPipelines]
      <bool opaqueOnly, bool withGi = false>(atlantis::rhi::CommandList& cmd) {
    // Plan 0026 Milestone 2 (ADR-0071 P5, Proposed Correction): the sky
    // draws strictly before every DrawItem below -- a correctness
    // requirement, not merely a convenience (see this function's own
    // header comment). Reuses the same fixed fullscreen-triangle
    // geometry the output-transform pass below already uses, and
    // environmentLighting's own already-realized cubemap/sampler --
    // no new caller-owned resource.
    if (!blackSkyBackground) {
      if (!withGi && proceduralSkyPipeline != nullptr) {
        // Spec 0356 / ADR 0390: procedural sky reads CameraUniform only (no cubemap required).
        ATL_PROFILE_GPU_SCOPE(cmd, "Sky");
        cmd.bindPipeline(*proceduralSkyPipeline);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        cmd.bindUniformBuffer(cameraUniformBuffer);
        cmd.drawIndexed(3);
      } else if (skyPipeline != nullptr) {
        ATL_PROFILE_GPU_SCOPE(cmd, "Sky");
        if (environmentLighting == nullptr) {
          ATLANTIS_CHECK_MSG(false, "a non-null skyPipeline requires frame-scoped EnvironmentLighting");
        } else {
          cmd.bindPipeline(withGi ? *diffuseGi->skyPipeline : *skyPipeline);
          cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
          cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
          cmd.bindUniformBuffer(cameraUniformBuffer);
          cmd.bindTexture(1, environmentLighting->prefilteredEnvironment, environmentLighting->environmentSampler);
          cmd.drawIndexed(3);
        }
      }
    }

    // Plan 0042 Milestone 3 (ADR-0090 Decision 2): non-blended items in
    // caller order, then blended items back-to-front.
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
    DrawRegions drawRegions(cmd);
#endif
    // Select the recording path once so ordinary draws do not inspect planar state.
    const auto record = [&]<DrawView view, bool useAo>(const PlanarReflectionInput* reflection) {
      std::size_t cursor = 0;
      while (cursor < drawOrder.size()) {
        const std::uint32_t index = drawOrder[cursor];
        const DrawItem& item = drawItems[index];
        const bool blended = isBlended(item);
        if constexpr (opaqueOnly) {
          if (blended) break;
        }
        if constexpr (withGi) {
          if (!diffuseGi->materialPipelines[index]) {
            ++cursor;
            continue;
          }
        }
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
        drawRegions.onItem(blended);
#endif
        const bool receivesPlanar = (view == DrawView::MainWithPlanar) && item.planarReceiver;
        rhi::Pipeline* skinPipeline =
            (!blended && !receivesPlanar && !withGi && item.skinBuffer != nullptr && skinning &&
             skinning->jointPaletteBuffer && index < skinning->mainPipelinesByDrawItem.size())
                ? skinning->mainPipelinesByDrawItem[index]
                : nullptr;
        if (skinPipeline != nullptr) {
          std::size_t runEnd = cursor + 1;
          while (runEnd < drawOrder.size()) {
            const std::uint32_t nextIdx = drawOrder[runEnd];
            const DrawItem& nextItem = drawItems[nextIdx];
            if (isBlended(nextItem)) break;
            if constexpr (view == DrawView::MainWithPlanar) {
              if (nextItem.planarReceiver) break;
            }
            if (nextIdx >= skinning->mainPipelinesByDrawItem.size() ||
                skinning->mainPipelinesByDrawItem[nextIdx] != skinPipeline) {
              break;
            }
            if (nextItem.material != item.material || nextItem.mesh != item.mesh ||
                nextItem.skinBuffer != item.skinBuffer) {
              break;
            }
            if (localShadow && nextItem.localShadowPipeline != item.localShadowPipeline) break;
            if constexpr (useAo) {
              if (ambientOcclusion->receivers[nextIdx].pipeline != ambientOcclusion->receivers[index].pipeline ||
                  ambientOcclusion->receivers[nextIdx].binding != ambientOcclusion->receivers[index].binding) {
                break;
              }
            }
            ++runEnd;
          }
          const std::span<const std::uint32_t> run{drawOrder.data() + cursor, runEnd - cursor};
          if (const auto firstInstance = writeSkinnedInstances(skinning, skinCursor, drawItems, run)) {
            if constexpr (useAo) {
              drawInstancedBatch<view>(cmd, *skinPipeline, *skinning->instanceBuffer, item,
                                       static_cast<std::uint32_t>(run.size()), *firstInstance, cameraUniformBuffer,
                                       environmentLighting, shadowMap, shadowMapSampler, localShadow, item.skinBuffer,
                                       skinning->jointPaletteBuffer,
                                       AmbientOcclusionDrawBinding{*ambientOcclusion, ambientOcclusion->receivers[index]});
            } else {
              drawInstancedBatch<view>(cmd, *skinPipeline, *skinning->instanceBuffer, item,
                                       static_cast<std::uint32_t>(run.size()), *firstInstance, cameraUniformBuffer,
                                       environmentLighting, shadowMap, shadowMapSampler, localShadow, item.skinBuffer,
                                       skinning->jointPaletteBuffer);
            }
            ++drawStats.mainPassDrawCalls;
            cursor = runEnd;
            continue;
          }
        }
        rhi::Pipeline* fwdProbeGiPipe =
            (!receivesPlanar && !withGi && !useAo && item.skinBuffer == nullptr && activeProbeWorldGi != nullptr &&
             index < activeProbeGiPipelines.size())
                ? activeProbeGiPipelines[index]
                : nullptr;
        rhi::Pipeline* instPipeline =
            (!receivesPlanar && !withGi && fwdProbeGiPipe == nullptr && item.skinBuffer == nullptr &&
             !item.hasEmissiveOverride && instancing && index < instancing->mainPipelinesByDrawItem.size())
                ? instancing->mainPipelinesByDrawItem[index]
                : nullptr;
        if (instPipeline != nullptr) {
          std::size_t runEnd = cursor + 1;
          while (runEnd < drawOrder.size()) {
            const std::uint32_t nextIdx = drawOrder[runEnd];
            const DrawItem& nextItem = drawItems[nextIdx];
            if (nextItem.skinBuffer != nullptr || nextItem.hasEmissiveOverride) break;
            if constexpr (view == DrawView::MainWithPlanar) {
              if (nextItem.planarReceiver) break;
            }
            if (nextIdx >= instancing->mainPipelinesByDrawItem.size() ||
                instancing->mainPipelinesByDrawItem[nextIdx] != instPipeline) {
              break;
            }
            if (nextItem.material != item.material || nextItem.mesh != item.mesh || !sameWindProfile(nextItem, item)) break;
            if (localShadow && nextItem.localShadowPipeline != item.localShadowPipeline) break;
            if constexpr (useAo) {
              if (ambientOcclusion->receivers[nextIdx].pipeline != ambientOcclusion->receivers[index].pipeline ||
                  ambientOcclusion->receivers[nextIdx].binding != ambientOcclusion->receivers[index].binding) {
                break;
              }
            }
            ++runEnd;
          }
          const std::span<const std::uint32_t> run{drawOrder.data() + cursor, runEnd - cursor};
          if (const auto firstInstance = writeInstanceMatrices(instancing, instanceCursor, drawItems, run)) {
            if constexpr (useAo) {
              drawInstancedBatch<view>(cmd, *instPipeline, *instancing->instanceBuffer, item,
                                       static_cast<std::uint32_t>(run.size()), *firstInstance, cameraUniformBuffer,
                                       environmentLighting, shadowMap, shadowMapSampler, localShadow, nullptr, nullptr,
                                       AmbientOcclusionDrawBinding{*ambientOcclusion, ambientOcclusion->receivers[index]});
            } else {
              drawInstancedBatch<view>(cmd, *instPipeline, *instancing->instanceBuffer, item,
                                       static_cast<std::uint32_t>(run.size()), *firstInstance, cameraUniformBuffer,
                                       environmentLighting, shadowMap, shadowMapSampler, localShadow, nullptr, nullptr);
            }
            ++drawStats.mainPassDrawCalls;
            cursor = runEnd;
            continue;
          }
        }
        if (fwdProbeGiPipe != nullptr) {
          drawOne<DrawView::Main>(cmd, item, cameraUniformBuffer, environmentLighting, shadowMap, shadowMapSampler,
                                  localShadow, nullptr, nullptr,
                                  BlendProbeGiBinding{fwdProbeGiPipe, activeProbeWorldGi});
          ++drawStats.mainPassDrawCalls;
          ++cursor;
          continue;
        }
        auto* giPipeline = withGi ? diffuseGi->materialPipelines[index] : nullptr;
        if constexpr (useAo) {
          drawOne<view, withGi>(cmd, item, cameraUniformBuffer, environmentLighting, shadowMap, shadowMapSampler,
                               localShadow, reflection, giPipeline,
                               AmbientOcclusionDrawBinding{*ambientOcclusion, ambientOcclusion->receivers[index]});
        } else {
          drawOne<view, withGi>(cmd, item, cameraUniformBuffer, environmentLighting, shadowMap, shadowMapSampler,
                               localShadow, reflection, giPipeline);
        }
        ++drawStats.mainPassDrawCalls;
        ++cursor;
      }
    };
    if (ambientOcclusion) {
      if (meshPlanar) record.template operator()<DrawView::MainWithPlanar, true>(meshPlanar);
      else record.template operator()<DrawView::Main, true>(nullptr);
    } else {
      if (meshPlanar) record.template operator()<DrawView::MainWithPlanar, false>(meshPlanar);
      else record.template operator()<DrawView::Main, false>(nullptr);
    }
  };
  const auto drawBlends = [&, planar = meshPlanar, localShadow, vfxParticles](rhi::CommandList& cmd) {
    const auto begin = std::ranges::find_if(drawOrder, [&](auto index) { return isBlended(drawItems[index]); });
    std::size_t cursor = static_cast<std::size_t>(begin - drawOrder.begin());
    std::size_t blendEnd = cursor;
    while (blendEnd < drawOrder.size() &&
           drawItems[drawOrder[blendEnd]].material->alphaMode() != MaterialAlphaMode::Additive) {
      ++blendEnd;
    }

    const auto emitSceneRun = [&](std::size_t& cur, std::size_t limit) {
      const std::uint32_t index = drawOrder[cur];
      const DrawItem& item = drawItems[index];
      const bool receivesPlanar = (planar != nullptr) && item.planarReceiver;
      rhi::Pipeline* blendGiPipe =
          (!receivesPlanar && item.skinBuffer == nullptr && activeProbeWorldGi != nullptr &&
           index < activeProbeGiPipelines.size())
              ? activeProbeGiPipelines[index]
              : nullptr;
      rhi::Pipeline* instPipeline =
          (!receivesPlanar && blendGiPipe == nullptr && item.skinBuffer == nullptr && instancing &&
           index < instancing->mainPipelinesByDrawItem.size())
              ? instancing->mainPipelinesByDrawItem[index]
              : nullptr;
      if (instPipeline != nullptr) {
        std::size_t runEnd = cur + 1;
        while (runEnd < limit) {
          const std::uint32_t nextIdx = drawOrder[runEnd];
          const DrawItem& nextItem = drawItems[nextIdx];
          if (nextItem.skinBuffer != nullptr) break;
          if (planar != nullptr && nextItem.planarReceiver) break;
          if (nextIdx >= instancing->mainPipelinesByDrawItem.size() ||
              instancing->mainPipelinesByDrawItem[nextIdx] != instPipeline) {
            break;
          }
          if (nextItem.material != item.material || nextItem.mesh != item.mesh) break;
          if (localShadow && nextItem.localShadowPipeline != item.localShadowPipeline) break;
          ++runEnd;
        }
        const std::span<const std::uint32_t> run{drawOrder.data() + cur, runEnd - cur};
        if (const auto firstInstance = writeInstanceMatrices(instancing, instanceCursor, drawItems, run)) {
          if (planar) {
            drawInstancedBatch<DrawView::MainWithPlanar>(
                cmd, *instPipeline, *instancing->instanceBuffer, item, static_cast<std::uint32_t>(run.size()),
                *firstInstance, cameraUniformBuffer, environmentLighting, shadowMap, shadowMapSampler, localShadow,
                nullptr, nullptr);
          } else {
            drawInstancedBatch<DrawView::Main>(cmd, *instPipeline, *instancing->instanceBuffer, item,
                                               static_cast<std::uint32_t>(run.size()), *firstInstance,
                                               cameraUniformBuffer, environmentLighting, shadowMap, shadowMapSampler,
                                               localShadow, nullptr, nullptr);
          }
          ++drawStats.mainPassDrawCalls;
          cur = runEnd;
          return;
        }
      }
      if (blendGiPipe != nullptr)
        drawOne<DrawView::Main>(cmd, item, cameraUniformBuffer, environmentLighting, shadowMap, shadowMapSampler,
                                localShadow, nullptr, nullptr,
                                BlendProbeGiBinding{blendGiPipe, activeProbeWorldGi});
      else if (planar)
        drawOne<DrawView::MainWithPlanar>(cmd, item, cameraUniformBuffer, environmentLighting, shadowMap,
                                          shadowMapSampler, localShadow, planar, nullptr);
      else
        drawOne<DrawView::Main>(cmd, item, cameraUniformBuffer, environmentLighting, shadowMap,
                                shadowMapSampler, localShadow, nullptr, nullptr);
      ++drawStats.mainPassDrawCalls;
      ++cur;
    };

    const auto meshDistSq = [&](std::uint32_t drawIndex) -> float {
      if (!cameraWorldPosition.has_value()) return 0.0f;
      const DrawItem& item = drawItems[drawIndex];
      const auto p = transformPoint(item.objectToWorld, item.mesh->localBoundsCentre());
      const auto& c = *cameraWorldPosition;
      const float dx = p[0] - c[0];
      const float dy = p[1] - c[1];
      const float dz = p[2] - c[2];
      return dx * dx + dy * dy + dz * dz;
    };

    rhi::Buffer* const vfxGiParams =
        (opaqueProbe && opaqueProbe->probeWorldGi) ? &opaqueProbe->probeWorldGi->paramsBuffer : nullptr;
    rhi::Buffer* const vfxGiSlots =
        (opaqueProbe && opaqueProbe->probeWorldGi) ? &opaqueProbe->probeWorldGi->currProbeBuffer : nullptr;

    // Spec 0290 R2 / ADR 0327 D3: hardware-instanced 3D VFX Mesh particles (PremultipliedAlpha).
    if (vfxParticles != nullptr && !vfxParticles->blendMeshBatches.empty()) {
      drawStats.mainPassDrawCalls += recordVfxMeshBatches(cmd, cameraUniformBuffer, *vfxParticles,
                                                          vfxParticles->blendMeshBatches, vfxGiParams, vfxGiSlots);
    }

    // Spec 0278 R2: two-pointer back-to-front merge interleaving scene Blend meshes and Blend VFX particles.
    const std::size_t vfxBlendCount = vfxParticles != nullptr ? vfxParticles->blendParticles.size() : 0U;
    std::size_t vfxBlendIdx = 0U;
    const std::size_t vfxRibbonCount = vfxParticles != nullptr ? vfxParticles->blendRibbonBatches.size() : 0U;
    std::size_t vfxRibbonIdx = 0U;
    while (cursor < blendEnd || vfxBlendIdx < vfxBlendCount || vfxRibbonIdx < vfxRibbonCount) {
      const float meshD = cursor < blendEnd ? meshDistSq(drawOrder[cursor]) : -1.0f;
      const float sprD = vfxBlendIdx < vfxBlendCount ? vfxParticles->blendParticles[vfxBlendIdx].sortDistanceSq : -1.0f;
      const float ribD = vfxRibbonIdx < vfxRibbonCount ? vfxParticles->blendRibbonBatches[vfxRibbonIdx].sortDistanceSq : -1.0f;
      if (vfxBlendIdx < vfxBlendCount && sprD >= meshD && sprD >= ribD) {
        const float barrier = std::max(meshD, ribD);
        std::size_t vfxRunEnd = vfxBlendIdx + 1U;
        while (vfxRunEnd < vfxBlendCount &&
               vfxParticles->blendParticles[vfxRunEnd].sortDistanceSq >= barrier) {
          ++vfxRunEnd;
        }
        drawStats.mainPassDrawCalls +=
            recordVfxBlendRange(cmd, cameraUniformBuffer, *vfxParticles, vfxBlendIdx, vfxRunEnd,
                                vfxGiParams, vfxGiSlots);
        vfxBlendIdx = vfxRunEnd;
      } else if (vfxRibbonIdx < vfxRibbonCount && ribD >= meshD) {
        drawStats.mainPassDrawCalls += recordVfxRibbonRange(
            cmd, cameraUniformBuffer, *vfxParticles, vfxParticles->blendRibbonBatches, vfxRibbonIdx, vfxRibbonIdx + 1U,
            vfxGiParams, vfxGiSlots);
        ++vfxRibbonIdx;
      } else {
        const float barrier = std::max(sprD, ribD);
        std::size_t meshRunLimit = cursor + 1U;
        while (meshRunLimit < blendEnd && meshDistSq(drawOrder[meshRunLimit]) > barrier) {
          ++meshRunLimit;
        }
        emitSceneRun(cursor, meshRunLimit);
      }
    }

    // Scene Additive meshes followed by state-sorted Additive VFX particle batches.
    while (cursor < drawOrder.size()) {
      emitSceneRun(cursor, drawOrder.size());
    }
    if (vfxParticles != nullptr) {
      drawStats.mainPassDrawCalls +=
          recordVfxAdditiveBatches(cmd, cameraUniformBuffer, *vfxParticles, vfxGiParams, vfxGiSlots);
    }
  };
  const auto drawFoliageScatter = [&, foliageScatter, runFoliageScatter, opaqueProbe](rhi::CommandList& cmd) {
    if (!runFoliageScatter) return;
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
    ATL_PROFILE_GPU_SCOPE(cmd, "GPU Foliage Scatter");
#endif
    cmd.bindPipeline(opaqueProbe ? foliageScatter->deferredPipeline : *foliageScatter->forwardPipeline);
    cmd.bindUniformBuffer(cameraUniformBuffer);
    cmd.bindVertexBuffer(foliageScatter->tuftVertexBuffer);
    cmd.bindIndexBuffer(foliageScatter->tuftIndexBuffer);
    cmd.bindStorageBuffer(foliageScatter->instanceBuffer);
    cmd.pushConstant(&foliageScatter->pushConstants, sizeof(foliageScatter->pushConstants));
    cmd.drawIndexedIndirect(foliageScatter->indirectBuffer, 0U);
    ++drawStats.mainPassDrawCalls;
  };
  if (opaqueProbe) {
    builder.setExecute(drawPass, [&](rhi::CommandList& cmd) {
      if (!opaqueProbe->mixedMaterials) {
        drawStats.mainPassDrawCalls += recordOpaqueMaterials(cmd, cameraUniformBuffer, drawItems, drawOrder, instancing,
                                                             &instanceCursor, skinning, &skinCursor);
        drawFoliageScatter(cmd);
        return;
      }
      std::size_t cursor = 0;
      while (cursor < drawOrder.size()) {
        const auto index = drawOrder[cursor];
        const auto& item = drawItems[index];
        if (isBlended(item)) break;
        const auto layout = item.material->pushConstantLayout();
        if (layout == MaterialPushConstantLayout::PbrDirectLit ||
            layout == MaterialPushConstantLayout::PbrTerrainSplat ||
            layout == MaterialPushConstantLayout::PbrTerrainSplatArray) {
          const bool excluded = !opaqueProbe->aoReceivers.empty() && !opaqueProbe->aoReceivers[index];
          rhi::Pipeline* skinPipeline =
              (layout == MaterialPushConstantLayout::PbrDirectLit && item.skinBuffer != nullptr && skinning &&
               skinning->jointPaletteBuffer && index < skinning->mainPipelinesByDrawItem.size())
                  ? skinning->mainPipelinesByDrawItem[index]
                  : nullptr;
          if (skinPipeline != nullptr) {
            std::size_t runEnd = cursor + 1;
            while (runEnd < drawOrder.size()) {
              const auto nextIdx = drawOrder[runEnd];
              const auto& nextItem = drawItems[nextIdx];
              if (isBlended(nextItem)) break;
              if (nextItem.material->pushConstantLayout() != MaterialPushConstantLayout::PbrDirectLit) break;
              const bool nextExcluded = !opaqueProbe->aoReceivers.empty() && !opaqueProbe->aoReceivers[nextIdx];
              if (nextExcluded != excluded) break;
              if (nextIdx >= skinning->mainPipelinesByDrawItem.size() ||
                  skinning->mainPipelinesByDrawItem[nextIdx] != skinPipeline) {
                break;
              }
              if (nextItem.material != item.material || nextItem.mesh != item.mesh ||
                  nextItem.skinBuffer != item.skinBuffer) {
                break;
              }
              ++runEnd;
            }
            const std::span<const std::uint32_t> run{drawOrder.data() + cursor, runEnd - cursor};
            if (const auto firstInstance = writeSkinnedInstances(skinning, skinCursor, drawItems, run)) {
              recordOpaqueMaterialBatch(cmd, cameraUniformBuffer, *skinPipeline, *skinning->instanceBuffer, item,
                                        static_cast<std::uint32_t>(run.size()), *firstInstance, excluded,
                                        item.skinBuffer, skinning->jointPaletteBuffer);
              ++drawStats.mainPassDrawCalls;
              cursor = runEnd;
              continue;
            }
          }
          rhi::Pipeline* instPipeline =
              (layout == MaterialPushConstantLayout::PbrDirectLit && item.skinBuffer == nullptr &&
               !item.hasEmissiveOverride && instancing && index < instancing->mainPipelinesByDrawItem.size())
                  ? instancing->mainPipelinesByDrawItem[index]
                  : nullptr;
          if (instPipeline != nullptr) {
            std::size_t runEnd = cursor + 1;
            while (runEnd < drawOrder.size()) {
              const auto nextIdx = drawOrder[runEnd];
              const auto& nextItem = drawItems[nextIdx];
              if (isBlended(nextItem) || nextItem.skinBuffer != nullptr || nextItem.hasEmissiveOverride) break;
              if (nextItem.material->pushConstantLayout() != MaterialPushConstantLayout::PbrDirectLit) break;
              const bool nextExcluded = !opaqueProbe->aoReceivers.empty() && !opaqueProbe->aoReceivers[nextIdx];
              if (nextExcluded != excluded) break;
              if (nextIdx >= instancing->mainPipelinesByDrawItem.size() ||
                  instancing->mainPipelinesByDrawItem[nextIdx] != instPipeline) {
                break;
              }
              if (nextItem.material != item.material || nextItem.mesh != item.mesh || !sameWindProfile(nextItem, item)) break;
              ++runEnd;
            }
            const std::span<const std::uint32_t> run{drawOrder.data() + cursor, runEnd - cursor};
            if (const auto firstInstance = writeInstanceMatrices(instancing, instanceCursor, drawItems, run)) {
              recordOpaqueMaterialBatch(cmd, cameraUniformBuffer, *instPipeline, *instancing->instanceBuffer, item,
                                        static_cast<std::uint32_t>(run.size()), *firstInstance, excluded);
              ++drawStats.mainPassDrawCalls;
              cursor = runEnd;
              continue;
            }
          }
          recordOpaqueMaterial(cmd, cameraUniformBuffer, item, excluded);
          ++drawStats.mainPassDrawCalls;
          ++cursor;
        } else {
          rhi::Pipeline* skinPipeline =
              (item.skinBuffer != nullptr && skinning && skinning->jointPaletteBuffer &&
               index < skinning->mainPipelinesByDrawItem.size())
                  ? skinning->mainPipelinesByDrawItem[index]
                  : nullptr;
          if (skinPipeline != nullptr) {
            std::size_t runEnd = cursor + 1;
            while (runEnd < drawOrder.size()) {
              const auto nextIdx = drawOrder[runEnd];
              const auto& nextItem = drawItems[nextIdx];
              if (isBlended(nextItem)) break;
              if (nextItem.material->pushConstantLayout() == MaterialPushConstantLayout::PbrDirectLit ||
                  nextItem.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplat ||
                  nextItem.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplatArray) break;
              if (nextIdx >= skinning->mainPipelinesByDrawItem.size() ||
                  skinning->mainPipelinesByDrawItem[nextIdx] != skinPipeline) {
                break;
              }
              if (nextItem.material != item.material || nextItem.mesh != item.mesh ||
                  nextItem.skinBuffer != item.skinBuffer) {
                break;
              }
              ++runEnd;
            }
            const std::span<const std::uint32_t> run{drawOrder.data() + cursor, runEnd - cursor};
            if (const auto firstInstance = writeSkinnedInstances(skinning, skinCursor, drawItems, run)) {
              drawInstancedBatch<DrawView::DeferredPassthrough>(
                  cmd, *skinPipeline, *skinning->instanceBuffer, item, static_cast<std::uint32_t>(run.size()),
                  *firstInstance, cameraUniformBuffer, environmentLighting, shadowMap, shadowMapSampler, localShadow,
                  item.skinBuffer, skinning->jointPaletteBuffer);
              ++drawStats.mainPassDrawCalls;
              cursor = runEnd;
              continue;
            }
          }
          rhi::Pipeline* instPipeline =
              (layout == MaterialPushConstantLayout::PbrDirectLit && item.skinBuffer == nullptr &&
               !item.hasEmissiveOverride && instancing && index < instancing->mainPipelinesByDrawItem.size())
                  ? instancing->mainPipelinesByDrawItem[index]
                  : nullptr;
          if (instPipeline != nullptr) {
            std::size_t runEnd = cursor + 1;
            while (runEnd < drawOrder.size()) {
              const auto nextIdx = drawOrder[runEnd];
              const auto& nextItem = drawItems[nextIdx];
              if (isBlended(nextItem) || nextItem.skinBuffer != nullptr || nextItem.hasEmissiveOverride) break;
              if (nextItem.material->pushConstantLayout() == MaterialPushConstantLayout::PbrDirectLit ||
                  nextItem.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplat ||
                  nextItem.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplatArray) break;
              if (nextIdx >= instancing->mainPipelinesByDrawItem.size() ||
                  instancing->mainPipelinesByDrawItem[nextIdx] != instPipeline) {
                break;
              }
              if (nextItem.material != item.material || nextItem.mesh != item.mesh) break;
              ++runEnd;
            }
            const std::span<const std::uint32_t> run{drawOrder.data() + cursor, runEnd - cursor};
            if (const auto firstInstance = writeInstanceMatrices(instancing, instanceCursor, drawItems, run)) {
              drawInstancedBatch<DrawView::DeferredPassthrough>(
                  cmd, *instPipeline, *instancing->instanceBuffer, item, static_cast<std::uint32_t>(run.size()),
                  *firstInstance, cameraUniformBuffer, environmentLighting, shadowMap, shadowMapSampler, localShadow,
                  nullptr, nullptr);
              ++drawStats.mainPassDrawCalls;
              cursor = runEnd;
              continue;
            }
          }
          drawOne<DrawView::DeferredPassthrough>(cmd, item, cameraUniformBuffer, environmentLighting, shadowMap,
                                                shadowMapSampler, localShadow, nullptr, nullptr);
          ++drawStats.mainPassDrawCalls;
          ++cursor;
        }
      }
      drawFoliageScatter(cmd);
    });
  } else if (diffuseGi) {
    builder.setExecute(drawPass, [recordScene](rhi::CommandList& cmd) { recordScene.template operator()<true, true>(cmd); });
  } else if (opaqueOnly || temporal || depthOfField || projectedDecals || waterSurfaces) {
    builder.setExecute(drawPass, [recordScene, drawFoliageScatter](rhi::CommandList& cmd) {
      recordScene.template operator()<true>(cmd);
      drawFoliageScatter(cmd);
    });
  } else if (vfxParticles != nullptr && vfxParticles->hasBlendPassVfx()) {
    builder.setExecute(drawPass, [recordScene, drawFoliageScatter, drawBlends](rhi::CommandList& cmd) {
      recordScene.template operator()<true>(cmd);
      drawFoliageScatter(cmd);
      drawBlends(cmd);
    });
  } else if (runFoliageScatter) {
    builder.setExecute(drawPass, [recordScene, drawFoliageScatter, drawBlends](rhi::CommandList& cmd) {
      recordScene.template operator()<true>(cmd);
      drawFoliageScatter(cmd);
      drawBlends(cmd);
    });
  } else {
    builder.setExecute(drawPass, [recordScene](rhi::CommandList& cmd) { recordScene.template operator()<false>(cmd); });
  }

  auto postResource = hdrResource;
  std::size_t postResourceIndex = 0U;
  auto* postColor = &hdrColorTarget;
  bool postIsPooledTransient = useHdrPool;
  transientHdrCandidates.push_back({0U, std::nullopt, &hdrColorTarget});
  const auto diffuseGiResourceBase = bloomResourceBase;
  if (diffuseGi) {
    const auto diffuseResponse = builder.declareResource("ssgi_diffuse_response");
    const auto diffuseFallback = builder.declareResource("ssgi_diffuse_fallback");
    const auto trace = builder.declareResource("ssgi_half_radiance");
    const auto composition = builder.declareResource("ssgi_composition");
    builder.writes(drawPass, diffuseResponse, rhi::ResourceState::ColorAttachmentOutput);
    builder.writes(drawPass, diffuseFallback, rhi::ResourceState::ColorAttachmentOutput);

    const auto tracePass = builder.declarePass("ssgi_trace");
    builder.reads(tracePass, depthResource, rhi::ResourceState::ShaderRead);
    builder.reads(tracePass, hdrResource, rhi::ResourceState::ShaderRead);
    builder.reads(tracePass, diffuseFallback, rhi::ResourceState::ShaderRead);
    builder.writes(tracePass, trace, rhi::ResourceState::ColorAttachmentOutput);
    builder.setExecute(tracePass, [&, diffuseGi](rhi::CommandList& cmd) {
      cmd.bindPipeline(diffuseGi->tracePipeline);
      cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
      cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
      cmd.bindDepthTexture(0, depthTarget, diffuseGi->sampler);
      cmd.bindTexture(1, resolveHdr(0U, &hdrColorTarget), diffuseGi->sampler);
      cmd.bindTexture(2, diffuseGi->fallback, diffuseGi->sampler);
      cmd.pushConstant(&diffuseGi->constants, sizeof(diffuseGi->constants));
      cmd.drawIndexed(3);
    });

    const auto compose = builder.declarePass("ssgi_diffuse_composition");
    builder.reads(compose, hdrResource, rhi::ResourceState::ShaderRead);
    builder.reads(compose, diffuseResponse, rhi::ResourceState::ShaderRead);
    builder.reads(compose, diffuseFallback, rhi::ResourceState::ShaderRead);
    builder.reads(compose, trace, rhi::ResourceState::ShaderRead);
    const bool blendAfterGi = diffuseGi->blendAfterComposition && !depthOfField && !projectedDecals && !waterSurfaces;
    if (blendAfterGi) {
      builder.reads(compose, depthResource, rhi::ResourceState::DepthAttachmentReadOnly);
      builder.reads(compose, shadowMapResource, rhi::ResourceState::ShaderRead);
    }
    builder.writes(compose, composition, rhi::ResourceState::ColorAttachmentOutput);
    builder.setExecute(compose, [&, diffuseGi, drawBlends, blendAfterGi](rhi::CommandList& cmd) {
      cmd.bindPipeline(diffuseGi->compositionPipeline);
      cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
      cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
      cmd.bindTexture(0, resolveHdr(0U, &hdrColorTarget), diffuseGi->sampler);
      cmd.bindTexture(1, diffuseGi->response, diffuseGi->sampler);
      cmd.bindTexture(2, diffuseGi->fallback, diffuseGi->sampler);
      cmd.bindTexture(3, diffuseGi->trace, diffuseGi->sampler);
      cmd.pushConstant(&diffuseGi->constants, sizeof(diffuseGi->constants));
      cmd.drawIndexed(3);
      if (blendAfterGi) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
        ATL_PROFILE_GPU_SCOPE(cmd, "SSGI transparent draws");
#endif
        drawBlends(cmd);
      }
    });
    postResource = composition;
    postResourceIndex = diffuseGiResourceBase + 3U;
    postColor = &diffuseGi->composition;
    postIsPooledTransient = false;
    bloomResourceBase += 4;
  }
  std::optional<render_graph::ResourceHandle> sharedTemporalPrevious;
  std::size_t sharedTemporalPreviousIndex = 0;
  if (temporal && temporal->previous) {
    sharedTemporalPreviousIndex = bloomResourceBase++;
    sharedTemporalPrevious = builder.declareResource("taa_history_previous");
  }
  const auto deferredGiResourceBase = bloomResourceBase;
  std::optional<render_graph::ResourceHandle> pwBomRes;
  std::optional<render_graph::ResourceHandle> pwRomaRes;
  std::optional<render_graph::ResourceHandle> pwSurfaceLitRes;
  std::optional<render_graph::ResourceHandle> pwCurrProbeRes;
  if (activeProbeWorldGi != nullptr) {
    ATLANTIS_CHECK_MSG(!(opaqueProbe && opaqueProbe->diffuseGi != nullptr),
                       "Deferred SSGI and ProbeWorld GI are mutually exclusive");
    const auto& pw = *activeProbeWorldGi;
    if (pw.readOnlyDebugFreeze) {
      // Spec 0385 R7 / Spec 0391 D4 / ADR 0416: converged Deferred ProbeWorld/ProbeSurfel read-only debug replay only.
      ATLANTIS_CHECK_MSG(deferredResolvePass.has_value(),
                         "readOnlyDebugFreeze requires Deferred resolve pass");
      ATLANTIS_CHECK_MSG(pw.screenProbeUpdatePipeline == nullptr && pw.currScreenProbeBuffer == nullptr,
                         "readOnlyDebugFreeze does not support ProbeHybrid screen-probe buffers");
      const auto currProbeRes = builder.declareResource("probe_world_slots_curr");
      pwCurrProbeRes = currProbeRes;
      const auto& sf = pw.surfel;
      const bool frozenSurfel =
          pw.useSurfaceCache && sf.maintainPipeline != nullptr && sf.tileIndexBuffer != nullptr &&
          sf.poolBuffer != nullptr && sf.tilesX > 0U && sf.tilesY > 0U;
      std::optional<render_graph::ResourceHandle> sfIndexFrozenRes, sfPoolFrozenRes;
      if (frozenSurfel) {
        sfIndexFrozenRes = builder.declareResource("surfel_index_scatter");
        sfPoolFrozenRes = builder.declareResource("surfel_pool_filter");
      }
      const auto probeConsumer = deferredResolvePass.value_or(drawPass);
      builder.reads(probeConsumer, currProbeRes, rhi::ResourceState::FragmentStorageRead);
      if (deferredResolvePass.has_value() && frozenSurfel) {
        builder.reads(*deferredResolvePass, *sfIndexFrozenRes, rhi::ResourceState::FragmentStorageRead);
        builder.reads(*deferredResolvePass, *sfPoolFrozenRes, rhi::ResourceState::FragmentStorageRead);
      }
      bloomResourceBase += 1U + (frozenSurfel ? 2U : 0U);
    } else {
    const auto& nu = pw.nearUpload;
    const bool runNearUpload = pw.useSurfaceCache && nu.stagingBuffer != nullptr &&
                               (nu.bomSizeBytes > 0U || nu.colOffsetsSizeBytes > 0U || nu.surfaceStaticSizeBytes > 0U ||
                                nu.probesSizeBytes > 0U || (nu.clearSurfaceLit && nu.clearSurfaceLitSizeBytes > 0U));
    const bool nuBom = runNearUpload && nu.bomSizeBytes > 0U;
    const bool nuCol = runNearUpload && nu.colOffsetsSizeBytes > 0U;
    const bool nuStat = runNearUpload && nu.surfaceStaticSizeBytes > 0U;
    const bool nuLit = runNearUpload && nu.clearSurfaceLit && nu.clearSurfaceLitSizeBytes > 0U;
    const bool nuCurrProbe = runNearUpload && nu.probesSizeBytes > 0U;
    const bool nuPrevProbe = nuCurrProbe && nu.writeBothProbeBuffers;
    const bool runRotate = pw.romaRotatePipeline != nullptr && pw.rotatePush.axisMask != 0U;
    const bool runLight = pw.useSurfaceCache && pw.lightSurfacesPipeline != nullptr && pw.surfaceLitBuffer != nullptr &&
                          pw.surfaceStaticBuffer != nullptr && pw.surfaceRecordCount > 0U;
    const bool runScreen = pw.screenProbeUpdatePipeline != nullptr && pw.screenParamsBuffer != nullptr &&
                           pw.prevScreenProbeBuffer != nullptr && pw.currScreenProbeBuffer != nullptr &&
                           pw.screenTilesX > 0U && pw.screenTilesY > 0U;
    const bool runFilter = runScreen && pw.screenProbeFilterPipeline != nullptr &&
                           pw.filteredScreenProbeBuffer != nullptr;
    const auto& sf = pw.surfel;
    const bool runSurfel = !runScreen && pw.useSurfaceCache && sf.tileDepthPipeline != nullptr &&
                           sf.maintainPipeline != nullptr && sf.tilePrefixPipeline != nullptr &&
                           sf.binScatterPipeline != nullptr && sf.spawnPipeline != nullptr &&
                           sf.lightPipeline != nullptr && sf.spatialFilterPipeline != nullptr &&
                           sf.paramsBuffer != nullptr && sf.poolBuffer != nullptr && sf.metaBuffer != nullptr &&
                           sf.tileIndexBuffer != nullptr && sf.tileScratchBuffer != nullptr &&
                           sf.rawIrrBuffer != nullptr && sf.tilesX > 0U && sf.tilesY > 0U;
    const auto& far = pw.farCascade;
    const bool runFar = pw.useSurfaceCache && far.probeSlotCount > 0U && far.bomBuffer != nullptr &&
                        far.axisBuffer != nullptr && far.romaBuffer != nullptr &&
                        far.columnOffsetsBuffer != nullptr && far.surfaceStaticBuffer != nullptr &&
                        far.surfaceLitBuffer != nullptr && far.paramsBuffer != nullptr;
    const bool runFarRotate = runFar && far.romaRotatePipeline != nullptr && far.rotatePush.axisMask != 0U;
    const bool runFarLight = runFar && pw.lightSurfacesPipeline != nullptr && far.surfaceRecordCount > 0U;
    std::optional<render_graph::ResourceHandle> bomRes;
    if (runRotate || nuBom) bomRes = builder.declareResource("probe_world_bom");
    std::optional<render_graph::ResourceHandle> nearUpColRes, nearUpStatRes, nearUpLitRes, nearUpCurrProbeRes;
    if (nuCol) nearUpColRes = builder.declareResource("probe_world_upload_col");
    if (nuStat) nearUpStatRes = builder.declareResource("probe_world_upload_stat");
    if (nuLit) nearUpLitRes = builder.declareResource("probe_world_upload_lit");
    if (nuCurrProbe) nearUpCurrProbeRes = builder.declareResource("probe_world_upload_curr_probe");
    const auto romaRes = builder.declareResource("probe_world_roma");
    const auto prevProbeRes = builder.declareResource("probe_world_slots_prev");
    const auto currProbeRes = builder.declareResource("probe_world_slots_curr");
    std::optional<render_graph::ResourceHandle> surfaceLitRes;
    if (runLight) surfaceLitRes = builder.declareResource("probe_world_surface_lit");
    pwBomRes = bomRes;
    pwRomaRes = romaRes;
    pwSurfaceLitRes = surfaceLitRes;
    pwCurrProbeRes = currProbeRes;
    std::optional<render_graph::ResourceHandle> prevScreenRes;
    std::optional<render_graph::ResourceHandle> currScreenRes;
    std::optional<render_graph::ResourceHandle> filteredScreenRes;
    if (runScreen) {
      prevScreenRes = builder.declareResource("screen_probe_anchors_prev");
      currScreenRes = builder.declareResource("screen_probe_anchors_curr");
      if (runFilter) filteredScreenRes = builder.declareResource("screen_probe_anchors_filtered");
    }
    std::optional<render_graph::ResourceHandle> farBomRes;
    std::optional<render_graph::ResourceHandle> farRomaRes;
    std::optional<render_graph::ResourceHandle> farSurfaceLitRes;
    if (runFarRotate) farBomRes = builder.declareResource("probe_world_far_bom");
    if (runFar) farRomaRes = builder.declareResource("probe_world_far_roma");
    if (runFarLight) farSurfaceLitRes = builder.declareResource("probe_world_far_surface_lit");
    std::optional<render_graph::ResourceHandle> sfMetaDepthRes, sfScratchDepthRes;
    std::optional<render_graph::ResourceHandle> sfPoolMaintRes, sfMetaMaintRes, sfScratchMaintRes;
    std::optional<render_graph::ResourceHandle> sfMetaPrefixRes, sfScratchPrefixRes, sfIndexPrefixRes;
    std::optional<render_graph::ResourceHandle> sfScratchScatterRes, sfIndexScatterRes;
    std::optional<render_graph::ResourceHandle> sfPoolSpawnRes, sfMetaSpawnRes, sfRawIrrSpawnRes;
    std::optional<render_graph::ResourceHandle> sfPoolLightRes, sfMetaLightRes, sfRawIrrLightRes;
    std::optional<render_graph::ResourceHandle> sfPoolFilterRes;
    if (runSurfel) {
      sfMetaDepthRes = builder.declareResource("surfel_meta_depth");
      sfScratchDepthRes = builder.declareResource("surfel_scratch_depth");
      sfPoolMaintRes = builder.declareResource("surfel_pool_maintain");
      sfMetaMaintRes = builder.declareResource("surfel_meta_maintain");
      sfScratchMaintRes = builder.declareResource("surfel_scratch_maintain");
      sfMetaPrefixRes = builder.declareResource("surfel_meta_prefix");
      sfScratchPrefixRes = builder.declareResource("surfel_scratch_prefix");
      sfIndexPrefixRes = builder.declareResource("surfel_index_prefix");
      sfScratchScatterRes = builder.declareResource("surfel_scratch_scatter");
      sfIndexScatterRes = builder.declareResource("surfel_index_scatter");
      sfPoolSpawnRes = builder.declareResource("surfel_pool_spawn");
      sfMetaSpawnRes = builder.declareResource("surfel_meta_spawn");
      sfRawIrrSpawnRes = builder.declareResource("surfel_raw_irr_spawn");
      sfPoolLightRes = builder.declareResource("surfel_pool_light");
      sfMetaLightRes = builder.declareResource("surfel_meta_light");
      sfRawIrrLightRes = builder.declareResource("surfel_raw_irr_light");
      sfPoolFilterRes = builder.declareResource("surfel_pool_filter");
    }

    if (runNearUpload) {
      const auto upPass = builder.declarePass("near_surface_cache_upload");
      if (nuBom) builder.writes(upPass, *bomRes, rhi::ResourceState::TransferDestination);
      if (nuCol) builder.writes(upPass, *nearUpColRes, rhi::ResourceState::TransferDestination);
      if (nuStat) builder.writes(upPass, *nearUpStatRes, rhi::ResourceState::TransferDestination);
      if (nuLit) builder.writes(upPass, *nearUpLitRes, rhi::ResourceState::TransferDestination);
      if (nuCurrProbe) builder.writes(upPass, *nearUpCurrProbeRes, rhi::ResourceState::TransferDestination);
      if (nuPrevProbe) builder.writes(upPass, prevProbeRes, rhi::ResourceState::TransferDestination);
      builder.setExecute(upPass, [&pw](rhi::CommandList& cmd) {
        const auto& u = pw.nearUpload;
        if (u.bomSizeBytes > 0U) cmd.copyBuffer(*u.stagingBuffer, pw.bomBuffer, u.bomSizeBytes, u.bomSrcOffset, 0U);
        if (u.colOffsetsSizeBytes > 0U) {
          cmd.copyBuffer(*u.stagingBuffer, *pw.columnOffsetsBuffer, u.colOffsetsSizeBytes, u.colOffsetsSrcOffset, 0U);
        }
        if (u.surfaceStaticSizeBytes > 0U) {
          cmd.copyBuffer(*u.stagingBuffer, *pw.surfaceStaticBuffer, u.surfaceStaticSizeBytes, u.surfaceStaticSrcOffset,
                         u.surfaceStaticDstOffset);
        }
        if (u.clearSurfaceLit && u.clearSurfaceLitSizeBytes > 0U) {
          cmd.fillBuffer(*pw.surfaceLitBuffer, u.clearSurfaceLitOffset, u.clearSurfaceLitSizeBytes, 0U);
        }
        if (u.probesSizeBytes > 0U) {
          cmd.copyBuffer(*u.stagingBuffer, pw.currProbeBuffer, u.probesSizeBytes, u.probesSrcOffset, 0U);
          if (u.writeBothProbeBuffers) {
            cmd.copyBuffer(*u.stagingBuffer, pw.prevProbeBuffer, u.probesSizeBytes, u.probesSrcOffset, 0U);
          }
        }
      });
    }

    if (runRotate) {
      const auto rotPass = builder.declarePass("roma_rotate");
      builder.reads(rotPass, *bomRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(rotPass, romaRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(rotPass, [&pw](rhi::CommandList& cmd) {
        cmd.bindComputePipeline(*pw.romaRotatePipeline);
        cmd.bindComputeStorageBuffer(0, pw.bomBuffer);
        cmd.bindComputeStorageBuffer(1, pw.axisBuffer);
        cmd.bindComputeStorageBuffer(2, pw.romaBuffer);
        cmd.pushComputeConstant(&pw.rotatePush, sizeof(pw.rotatePush));
        const std::uint32_t gx = (pw.rotatePush.resolution + 7U) / 8U;
        cmd.dispatch(gx, gx, 16U * pw.rotatePush.wordsPerColumn);
      });
    }

    if (runLight) {
      const auto lgtPass = builder.declarePass("light_surfaces");
      builder.reads(lgtPass, shadowMapResource, rhi::ResourceState::ComputeShaderSampledRead);
      if (opaqueProbeAtlas) builder.reads(lgtPass, *opaqueProbeAtlas, rhi::ResourceState::ComputeShaderSampledRead);
      if (bomRes) builder.reads(lgtPass, *bomRes, rhi::ResourceState::ComputeShaderRead);
      if (nuStat) builder.reads(lgtPass, *nearUpStatRes, rhi::ResourceState::ComputeShaderRead);
      if (nuLit) builder.reads(lgtPass, *nearUpLitRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(lgtPass, prevProbeRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(lgtPass, *surfaceLitRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(lgtPass, [&, activeProbeWorldGi, localShadow](rhi::CommandList& cmd) {
        const auto& input = *activeProbeWorldGi;
        cmd.bindComputePipeline(*input.lightSurfacesPipeline);
        cmd.bindComputeUniformBuffer(0, cameraUniformBuffer);
        cmd.bindComputeTexture(1, shadowMap, shadowMapSampler);
        if (localShadow) {
          cmd.bindComputeTexture(2, localShadow->atlas, localShadow->sampler);
        } else {
          cmd.bindComputeTexture(2, shadowMap, shadowMapSampler);
        }
        cmd.bindComputeStorageBuffer(3, input.paramsBuffer);
        cmd.bindComputeStorageBuffer(4, *input.surfaceStaticBuffer);
        cmd.bindComputeStorageBuffer(5, input.prevProbeBuffer);
        cmd.bindComputeStorageBuffer(6, *input.surfaceLitBuffer);
        cmd.bindComputeStorageBuffer(7, input.bomBuffer);
        cmd.dispatch((input.surfaceRecordCount + 63U) / 64U, 1U, 1U);
      });
    }

    if (runFarRotate) {
      const auto farRotPass = builder.declarePass("far_roma_rotate");
      builder.reads(farRotPass, *farBomRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(farRotPass, *farRomaRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(farRotPass, [&pw](rhi::CommandList& cmd) {
        const auto& f = pw.farCascade;
        cmd.bindComputePipeline(*f.romaRotatePipeline);
        cmd.bindComputeStorageBuffer(0, *f.bomBuffer);
        cmd.bindComputeStorageBuffer(1, *f.axisBuffer);
        cmd.bindComputeStorageBuffer(2, *f.romaBuffer);
        cmd.pushComputeConstant(&f.rotatePush, sizeof(f.rotatePush));
        const std::uint32_t gx = (f.rotatePush.resolution + 7U) / 8U;
        cmd.dispatch(gx, gx, 16U * f.rotatePush.wordsPerColumn);
      });
    }

    if (runFarLight) {
      const auto farLgtPass = builder.declarePass("far_light_surfaces");
      builder.reads(farLgtPass, shadowMapResource, rhi::ResourceState::ComputeShaderSampledRead);
      if (opaqueProbeAtlas) builder.reads(farLgtPass, *opaqueProbeAtlas, rhi::ResourceState::ComputeShaderSampledRead);
      if (farBomRes) builder.reads(farLgtPass, *farBomRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(farLgtPass, prevProbeRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(farLgtPass, *farSurfaceLitRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(farLgtPass, [&, activeProbeWorldGi, localShadow](rhi::CommandList& cmd) {
        const auto& input = *activeProbeWorldGi;
        const auto& f = input.farCascade;
        cmd.bindComputePipeline(*input.lightSurfacesPipeline);
        cmd.bindComputeUniformBuffer(0, cameraUniformBuffer);
        cmd.bindComputeTexture(1, shadowMap, shadowMapSampler);
        if (localShadow) {
          cmd.bindComputeTexture(2, localShadow->atlas, localShadow->sampler);
        } else {
          cmd.bindComputeTexture(2, shadowMap, shadowMapSampler);
        }
        cmd.bindComputeStorageBuffer(3, *f.paramsBuffer);
        cmd.bindComputeStorageBuffer(4, *f.surfaceStaticBuffer);
        cmd.bindComputeStorageBuffer(5, input.prevProbeBuffer);
        cmd.bindComputeStorageBuffer(6, *f.surfaceLitBuffer);
        cmd.bindComputeStorageBuffer(7, *f.bomBuffer);
        cmd.dispatch((f.surfaceRecordCount + 63U) / 64U, 1U, 1U);
      });
    }

    const auto updPass = builder.declarePass("world_probe_update");
    if (nuBom) builder.reads(updPass, *bomRes, rhi::ResourceState::ComputeShaderRead);
    if (nuCol) builder.reads(updPass, *nearUpColRes, rhi::ResourceState::ComputeShaderRead);
    if (nuStat) builder.reads(updPass, *nearUpStatRes, rhi::ResourceState::ComputeShaderRead);
    if (nuCurrProbe) builder.reads(updPass, *nearUpCurrProbeRes, rhi::ResourceState::ComputeShaderRead);
    builder.reads(updPass, romaRes, rhi::ResourceState::ComputeShaderRead);
    if (runLight) builder.reads(updPass, *surfaceLitRes, rhi::ResourceState::ComputeShaderRead);
    if (runFar) builder.reads(updPass, *farRomaRes, rhi::ResourceState::ComputeShaderRead);
    if (runFarLight) builder.reads(updPass, *farSurfaceLitRes, rhi::ResourceState::ComputeShaderRead);
    builder.reads(updPass, prevProbeRes, rhi::ResourceState::ComputeShaderRead);
    builder.writes(updPass, currProbeRes, rhi::ResourceState::ComputeShaderWrite);
    builder.setExecute(updPass, [&pw, environmentLighting, runFar](rhi::CommandList& cmd) {
      cmd.bindComputePipeline(pw.worldProbeUpdatePipeline);
      if (pw.useSurfaceCache) {
        const auto& skyTex = environmentLighting ? environmentLighting->prefilteredEnvironment : *pw.fallbackBlackCube;
        const auto& skySmp = environmentLighting ? environmentLighting->environmentSampler : *pw.fallbackCubeSampler;
        cmd.bindComputeTexture(0, skyTex, skySmp);
        cmd.bindComputeStorageBuffer(1, pw.paramsBuffer);
        cmd.bindComputeStorageBuffer(2, pw.axisBuffer);
        cmd.bindComputeStorageBuffer(3, pw.bomBuffer);
        cmd.bindComputeStorageBuffer(4, pw.romaBuffer);
        cmd.bindComputeStorageBuffer(5, *pw.columnOffsetsBuffer);
        cmd.bindComputeStorageBuffer(6, *pw.surfaceStaticBuffer);
        cmd.bindComputeStorageBuffer(7, *pw.surfaceLitBuffer);
        cmd.bindComputeStorageBuffer(8, pw.prevProbeBuffer);
        cmd.bindComputeStorageBuffer(9, pw.currProbeBuffer);
      } else {
        cmd.bindComputeStorageBuffer(0, pw.paramsBuffer);
        cmd.bindComputeStorageBuffer(1, pw.axisBuffer);
        cmd.bindComputeStorageBuffer(2, pw.romaBuffer);
        cmd.bindComputeStorageBuffer(3, *pw.surfaceRectBuffer);
        cmd.bindComputeStorageBuffer(4, *pw.surfaceAtlasBuffer);
        cmd.bindComputeStorageBuffer(5, pw.prevProbeBuffer);
        cmd.bindComputeStorageBuffer(6, pw.currProbeBuffer);
      }
      cmd.dispatch(pw.probeSlotCount, 1U, 1U);
      if (runFar) {
        // Spec 0284 / ADR 0321 D2: disjoint slot range [probeSlotCount..+far.probeSlotCount-1] (zero WAW hazard).
        const auto& f = pw.farCascade;
        const auto& skyTex = environmentLighting ? environmentLighting->prefilteredEnvironment : *pw.fallbackBlackCube;
        const auto& skySmp = environmentLighting ? environmentLighting->environmentSampler : *pw.fallbackCubeSampler;
        cmd.bindComputePipeline(pw.worldProbeUpdatePipeline);
        cmd.bindComputeTexture(0, skyTex, skySmp);
        cmd.bindComputeStorageBuffer(1, *f.paramsBuffer);
        cmd.bindComputeStorageBuffer(2, *f.axisBuffer);
        cmd.bindComputeStorageBuffer(3, *f.bomBuffer);
        cmd.bindComputeStorageBuffer(4, *f.romaBuffer);
        cmd.bindComputeStorageBuffer(5, *f.columnOffsetsBuffer);
        cmd.bindComputeStorageBuffer(6, *f.surfaceStaticBuffer);
        cmd.bindComputeStorageBuffer(7, *f.surfaceLitBuffer);
        cmd.bindComputeStorageBuffer(8, pw.prevProbeBuffer);
        cmd.bindComputeStorageBuffer(9, pw.currProbeBuffer);
        cmd.dispatch(f.probeSlotCount, 1U, 1U);
      }
    });

    if (runScreen) {
      const auto scrPass = builder.declarePass("screen_probe_update");
      if (nuBom) builder.reads(scrPass, *bomRes, rhi::ResourceState::ComputeShaderRead);
      if (nuCol) builder.reads(scrPass, *nearUpColRes, rhi::ResourceState::ComputeShaderRead);
      if (nuStat) builder.reads(scrPass, *nearUpStatRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(scrPass, depthResource, rhi::ResourceState::ComputeShaderSampledRead);
      builder.reads(scrPass, deferredRecords[1], rhi::ResourceState::ComputeShaderSampledRead);
      builder.reads(scrPass, deferredRecords[2], rhi::ResourceState::ComputeShaderSampledRead);
      builder.reads(scrPass, romaRes, rhi::ResourceState::ComputeShaderRead);
      if (runLight) builder.reads(scrPass, *surfaceLitRes, rhi::ResourceState::ComputeShaderRead);
      if (pw.useSurfaceCache) builder.reads(scrPass, prevProbeRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(scrPass, *prevScreenRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(scrPass, *currScreenRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(scrPass, [&, opaqueProbe, environmentLighting](rhi::CommandList& cmd) {
        const auto& input = *opaqueProbe->probeWorldGi;
        auto& sampler = opaqueProbe->recordSampler;
        cmd.bindComputePipeline(*input.screenProbeUpdatePipeline);
        cmd.bindComputeDepthTexture(0, depthTarget, sampler);
        cmd.bindComputeTexture(1, resolveHdr(resolvedShadingRecordIdx, opaqueProbe->records[1]), sampler);
        cmd.bindComputeTexture(2, resolveHdr(opaqueProbeResourceBase + 2U, opaqueProbe->records[2]), sampler);
        if (input.useSurfaceCache) {
          const auto& skyTex =
              environmentLighting ? environmentLighting->prefilteredEnvironment : *input.fallbackBlackCube;
          const auto& skySmp =
              environmentLighting ? environmentLighting->environmentSampler : *input.fallbackCubeSampler;
          cmd.bindComputeTexture(3, skyTex, skySmp);
          cmd.bindComputeStorageBuffer(4, input.paramsBuffer);
          cmd.bindComputeStorageBuffer(5, *input.screenParamsBuffer);
          cmd.bindComputeStorageBuffer(6, input.axisBuffer);
          cmd.bindComputeStorageBuffer(7, input.bomBuffer);
          cmd.bindComputeStorageBuffer(8, input.romaBuffer);
          cmd.bindComputeStorageBuffer(9, *input.columnOffsetsBuffer);
          cmd.bindComputeStorageBuffer(10, *input.surfaceStaticBuffer);
          cmd.bindComputeStorageBuffer(11, *input.surfaceLitBuffer);
          cmd.bindComputeStorageBuffer(12, *input.prevScreenProbeBuffer);
          cmd.bindComputeStorageBuffer(13, *input.currScreenProbeBuffer);
          cmd.bindComputeStorageBuffer(14, input.prevProbeBuffer);
        } else {
          cmd.bindComputeStorageBuffer(3, input.paramsBuffer);
          cmd.bindComputeStorageBuffer(4, *input.screenParamsBuffer);
          cmd.bindComputeStorageBuffer(5, input.axisBuffer);
          cmd.bindComputeStorageBuffer(6, input.romaBuffer);
          cmd.bindComputeStorageBuffer(7, *input.surfaceRectBuffer);
          cmd.bindComputeStorageBuffer(8, *input.surfaceAtlasBuffer);
          cmd.bindComputeStorageBuffer(9, *input.prevScreenProbeBuffer);
          cmd.bindComputeStorageBuffer(10, *input.currScreenProbeBuffer);
        }
        cmd.dispatch(input.screenTilesX, input.screenTilesY, 1U);
      });
      if (runFilter) {
        const auto fltPass = builder.declarePass("screen_probe_filter");
        builder.reads(fltPass, *currScreenRes, rhi::ResourceState::ComputeShaderRead);
        builder.writes(fltPass, *filteredScreenRes, rhi::ResourceState::ComputeShaderWrite);
        builder.setExecute(fltPass, [&pw](rhi::CommandList& cmd) {
          cmd.bindComputePipeline(*pw.screenProbeFilterPipeline);
          cmd.bindComputeStorageBuffer(0, *pw.screenParamsBuffer);
          cmd.bindComputeStorageBuffer(1, *pw.currScreenProbeBuffer);
          cmd.bindComputeStorageBuffer(2, *pw.filteredScreenProbeBuffer);
          cmd.dispatch((pw.screenTilesX + 7U) / 8U, (pw.screenTilesY + 7U) / 8U, 1U);
        });
      }
    }

    if (runSurfel) {
      const std::uint32_t surfelGroups = (sf.maxSurfels + 63U) / 64U;
      const std::uint32_t totalTiles = sf.tilesX * sf.tilesY;
      const std::uint32_t prefixBlocks = (totalTiles + 255U) / 256U;

      const auto depthPass = builder.declarePass("surfel_tile_depth");
      builder.reads(depthPass, depthResource, rhi::ResourceState::ComputeShaderSampledRead);
      builder.writes(depthPass, *sfMetaDepthRes, rhi::ResourceState::ComputeShaderWrite);
      builder.writes(depthPass, *sfScratchDepthRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(depthPass, [&, opaqueProbe](rhi::CommandList& cmd) {
        const auto& s = opaqueProbe->probeWorldGi->surfel;
        cmd.bindComputePipeline(*s.tileDepthPipeline);
        cmd.bindComputeDepthTexture(0, depthTarget, opaqueProbe->recordSampler);
        cmd.bindComputeStorageBuffer(1, *s.paramsBuffer);
        cmd.bindComputeStorageBuffer(2, *s.tileScratchBuffer);
        cmd.bindComputeStorageBuffer(3, *s.metaBuffer);
        cmd.dispatch(s.tilesX, s.tilesY, 1U);
      });

      const auto maintPass = builder.declarePass("surfel_maintain");
      if (nuBom) builder.reads(maintPass, *bomRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(maintPass, depthResource, rhi::ResourceState::ComputeShaderSampledRead);
      if (motionVectorsRes) {
        builder.reads(maintPass, *motionVectorsRes, rhi::ResourceState::ComputeShaderSampledRead);
      } else {
        builder.reads(maintPass, deferredRecords[1], rhi::ResourceState::ComputeShaderSampledRead);
      }
      builder.reads(maintPass, *sfMetaDepthRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(maintPass, *sfScratchDepthRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(maintPass, *sfPoolMaintRes, rhi::ResourceState::ComputeShaderWrite);
      builder.writes(maintPass, *sfMetaMaintRes, rhi::ResourceState::ComputeShaderWrite);
      builder.writes(maintPass, *sfScratchMaintRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(maintPass, [&, opaqueProbe, surfelGroups, runMotionVectors](rhi::CommandList& cmd) {
        const auto& input = *opaqueProbe->probeWorldGi;
        const auto& s = input.surfel;
        auto& sampler = opaqueProbe->recordSampler;
        cmd.bindComputePipeline(*s.maintainPipeline);
        cmd.bindComputeStorageBuffer(0, input.paramsBuffer);
        cmd.bindComputeStorageBuffer(1, *s.paramsBuffer);
        cmd.bindComputeStorageBuffer(2, input.bomBuffer);
        cmd.bindComputeStorageBuffer(3, *s.poolBuffer);
        cmd.bindComputeStorageBuffer(4, *s.metaBuffer);
        cmd.bindComputeStorageBuffer(5, *s.tileScratchBuffer);
        cmd.bindComputeStorageBuffer(6, *s.dynamicBodiesBuffer);
        cmd.bindComputeDepthTexture(7, depthTarget, sampler);
        cmd.bindComputeTexture(
            8,
            runMotionVectors ? opaqueProbe->motionVectors->target
                             : resolveHdr(resolvedShadingRecordIdx, opaqueProbe->records[1]),
            sampler);
        cmd.dispatch(surfelGroups, 1U, 1U);
      });

      const auto prefixPass = builder.declarePass("surfel_tile_prefix");
      builder.reads(prefixPass, *sfMetaMaintRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(prefixPass, *sfScratchMaintRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(prefixPass, *sfMetaPrefixRes, rhi::ResourceState::ComputeShaderWrite);
      builder.writes(prefixPass, *sfScratchPrefixRes, rhi::ResourceState::ComputeShaderWrite);
      builder.writes(prefixPass, *sfIndexPrefixRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(prefixPass, [&pw, prefixBlocks](rhi::CommandList& cmd) {
        const auto& s = pw.surfel;
        const auto dispatchStage = [&](std::uint32_t stage, std::uint32_t groups) {
          cmd.bindComputePipeline(*s.tilePrefixPipeline);
          cmd.bindComputeStorageBuffer(0, *s.paramsBuffer);
          cmd.bindComputeStorageBuffer(1, *s.metaBuffer);
          cmd.bindComputeStorageBuffer(2, *s.tileScratchBuffer);
          cmd.bindComputeStorageBuffer(3, *s.tileIndexBuffer);
          const SurfelPrefixPush push{.stage = stage};
          cmd.pushComputeConstant(&push, sizeof(push));
          cmd.dispatch(groups, 1U, 1U);
        };
        dispatchStage(0U, prefixBlocks);
        cmd.transitionResource(*s.metaBuffer, rhi::ResourceState::ComputeShaderWrite,
                               rhi::ResourceState::ComputeShaderWrite);
        cmd.transitionResource(*s.tileScratchBuffer, rhi::ResourceState::ComputeShaderWrite,
                               rhi::ResourceState::ComputeShaderWrite);
        dispatchStage(1U, 1U);
        cmd.transitionResource(*s.tileScratchBuffer, rhi::ResourceState::ComputeShaderWrite,
                               rhi::ResourceState::ComputeShaderWrite);
        cmd.transitionResource(*s.tileIndexBuffer, rhi::ResourceState::ComputeShaderWrite,
                               rhi::ResourceState::ComputeShaderWrite);
        dispatchStage(2U, prefixBlocks);
      });

      const auto scatterPass = builder.declarePass("surfel_bin_scatter");
      builder.reads(scatterPass, *sfPoolMaintRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(scatterPass, *sfScratchPrefixRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(scatterPass, *sfIndexPrefixRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(scatterPass, *sfScratchScatterRes, rhi::ResourceState::ComputeShaderWrite);
      builder.writes(scatterPass, *sfIndexScatterRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(scatterPass, [&pw, surfelGroups](rhi::CommandList& cmd) {
        const auto& s = pw.surfel;
        cmd.bindComputePipeline(*s.binScatterPipeline);
        cmd.bindComputeStorageBuffer(0, *s.paramsBuffer);
        cmd.bindComputeStorageBuffer(1, *s.poolBuffer);
        cmd.bindComputeStorageBuffer(2, *s.tileScratchBuffer);
        cmd.bindComputeStorageBuffer(3, *s.tileIndexBuffer);
        cmd.dispatch(surfelGroups, 1U, 1U);
      });

      const auto spawnPass = builder.declarePass("surfel_spawn");
      if (nuBom) builder.reads(spawnPass, *bomRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(spawnPass, depthResource, rhi::ResourceState::ComputeShaderSampledRead);
      builder.reads(spawnPass, deferredRecords[1], rhi::ResourceState::ComputeShaderSampledRead);
      builder.reads(spawnPass, deferredRecords[2], rhi::ResourceState::ComputeShaderSampledRead);
      if (motionVectorsRes) {
        builder.reads(spawnPass, *motionVectorsRes, rhi::ResourceState::ComputeShaderSampledRead);
      }
      builder.reads(spawnPass, *sfIndexScatterRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(spawnPass, *sfPoolMaintRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(spawnPass, *sfMetaPrefixRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(spawnPass, *sfPoolSpawnRes, rhi::ResourceState::ComputeShaderWrite);
      builder.writes(spawnPass, *sfMetaSpawnRes, rhi::ResourceState::ComputeShaderWrite);
      builder.writes(spawnPass, *sfRawIrrSpawnRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(spawnPass, [&, opaqueProbe, runMotionVectors](rhi::CommandList& cmd) {
        const auto& input = *opaqueProbe->probeWorldGi;
        const auto& s = input.surfel;
        auto& sampler = opaqueProbe->recordSampler;
        const auto& rec1 = resolveHdr(resolvedShadingRecordIdx, opaqueProbe->records[1]);
        cmd.bindComputePipeline(*s.spawnPipeline);
        cmd.bindComputeDepthTexture(0, depthTarget, sampler);
        cmd.bindComputeTexture(1, rec1, sampler);
        cmd.bindComputeTexture(2, resolveHdr(opaqueProbeResourceBase + 2U, opaqueProbe->records[2]), sampler);
        cmd.bindComputeStorageBuffer(3, input.paramsBuffer);
        cmd.bindComputeStorageBuffer(4, *s.paramsBuffer);
        cmd.bindComputeStorageBuffer(5, input.bomBuffer);
        cmd.bindComputeStorageBuffer(6, *s.tileIndexBuffer);
        cmd.bindComputeStorageBuffer(7, *s.poolBuffer);
        cmd.bindComputeStorageBuffer(8, *s.metaBuffer);
        cmd.bindComputeStorageBuffer(9, *s.rawIrrBuffer);
        cmd.bindComputeStorageBuffer(10, *s.dynamicBodiesBuffer);
        cmd.bindComputeTexture(11, runMotionVectors ? opaqueProbe->motionVectors->target : rec1, sampler);
        cmd.dispatch(s.tilesX, s.tilesY, 1U);
      });

      const auto lightPass = builder.declarePass("surfel_light");
      if (nuBom) builder.reads(lightPass, *bomRes, rhi::ResourceState::ComputeShaderRead);
      if (nuCol) builder.reads(lightPass, *nearUpColRes, rhi::ResourceState::ComputeShaderRead);
      if (nuStat) builder.reads(lightPass, *nearUpStatRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(lightPass, romaRes, rhi::ResourceState::ComputeShaderRead);
      if (runLight) builder.reads(lightPass, *surfaceLitRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(lightPass, prevProbeRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(lightPass, *sfMetaSpawnRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(lightPass, *sfPoolSpawnRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(lightPass, *sfRawIrrSpawnRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(lightPass, *sfPoolLightRes, rhi::ResourceState::ComputeShaderWrite);
      builder.writes(lightPass, *sfMetaLightRes, rhi::ResourceState::ComputeShaderWrite);
      builder.writes(lightPass, *sfRawIrrLightRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(lightPass, [&, opaqueProbe, environmentLighting](rhi::CommandList& cmd) {
        const auto& input = *opaqueProbe->probeWorldGi;
        const auto& s = input.surfel;
        const auto& skyTex =
            environmentLighting ? environmentLighting->prefilteredEnvironment : *input.fallbackBlackCube;
        const auto& skySmp =
            environmentLighting ? environmentLighting->environmentSampler : *input.fallbackCubeSampler;
        cmd.bindComputePipeline(*s.lightPipeline);
        cmd.bindComputeTexture(0, skyTex, skySmp);
        cmd.bindComputeStorageBuffer(1, input.paramsBuffer);
        cmd.bindComputeStorageBuffer(2, *s.paramsBuffer);
        cmd.bindComputeStorageBuffer(3, input.axisBuffer);
        cmd.bindComputeStorageBuffer(4, input.bomBuffer);
        cmd.bindComputeStorageBuffer(5, input.romaBuffer);
        cmd.bindComputeStorageBuffer(6, *input.columnOffsetsBuffer);
        cmd.bindComputeStorageBuffer(7, *input.surfaceStaticBuffer);
        cmd.bindComputeStorageBuffer(8, *input.surfaceLitBuffer);
        cmd.bindComputeStorageBuffer(9, input.prevProbeBuffer);
        cmd.bindComputeStorageBuffer(10, *s.metaBuffer);
        cmd.bindComputeStorageBuffer(11, *s.poolBuffer);
        cmd.bindComputeStorageBuffer(12, *s.rawIrrBuffer);
        cmd.dispatch(std::max(s.maxUpdatesPerFrame, 1U), 1U, 1U);
      });

      const auto sfFilterPass = builder.declarePass("surfel_spatial_filter");
      builder.reads(sfFilterPass, *sfIndexScatterRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(sfFilterPass, *sfMetaLightRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(sfFilterPass, *sfRawIrrLightRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(sfFilterPass, *sfPoolLightRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(sfFilterPass, *sfPoolFilterRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(sfFilterPass, [&pw](rhi::CommandList& cmd) {
        const auto& s = pw.surfel;
        cmd.bindComputePipeline(*s.spatialFilterPipeline);
        cmd.bindComputeStorageBuffer(0, *s.paramsBuffer);
        cmd.bindComputeStorageBuffer(1, *s.tileIndexBuffer);
        cmd.bindComputeStorageBuffer(2, *s.metaBuffer);
        cmd.bindComputeStorageBuffer(3, *s.rawIrrBuffer);
        cmd.bindComputeStorageBuffer(4, *s.poolBuffer);
        cmd.dispatch((std::max(s.maxUpdatesPerFrame, 1U) + 63U) / 64U, 1U, 1U);
      });
    }

    // Spec 0269 / ADR 0306 D1 & Spec 0345 / ADR 0379 D1: bind ProbeWorld to DeferredResolve or Forward drawPass.
    const auto probeConsumer = deferredResolvePass.value_or(drawPass);
    builder.reads(probeConsumer, currProbeRes, rhi::ResourceState::FragmentStorageRead);
    if (deferredResolvePass.has_value()) {
      if (runSurfel) {
        builder.reads(*deferredResolvePass, *sfIndexScatterRes, rhi::ResourceState::FragmentStorageRead);
        builder.reads(*deferredResolvePass, *sfPoolFilterRes, rhi::ResourceState::FragmentStorageRead);
      } else if (runFilter) {
        builder.reads(*deferredResolvePass, *filteredScreenRes, rhi::ResourceState::FragmentStorageRead);
      } else if (runScreen) {
        builder.reads(*deferredResolvePass, *currScreenRes, rhi::ResourceState::FragmentStorageRead);
      }
    }
    bloomResourceBase += 3U + ((runRotate || nuBom) ? 1U : 0U) + (nuCol ? 1U : 0U) + (nuStat ? 1U : 0U) +
                         (nuLit ? 1U : 0U) + (nuCurrProbe ? 1U : 0U) + (runLight ? 1U : 0U) + (runScreen ? 2U : 0U) +
                         (runFilter ? 1U : 0U) + (runFarRotate ? 1U : 0U) + (runFar ? 1U : 0U) +
                         (runFarLight ? 1U : 0U) + (runSurfel ? 17U : 0U);
    }
  } else if (opaqueProbe && opaqueProbe->diffuseGi) {
    const auto& gi = *opaqueProbe->diffuseGi;
    const auto traceTarget = builder.declareResource("deferred_ssgi_half_radiance");
    const auto composeTarget = builder.declareResource("deferred_ssgi_composition");
    std::optional<render_graph::ResourceHandle> prevTraceTarget;
    if (gi.previousTrace) {
      prevTraceTarget = builder.declareResource("deferred_ssgi_history_previous");
    }
    const auto tracePass = builder.declarePass("ssgi_trace");
    const auto compose = builder.declarePass("ssgi_diffuse_composition");
    for (auto pass : {tracePass, compose}) {
      builder.reads(pass, depthResource, rhi::ResourceState::ShaderRead);
      builder.reads(pass, hdrResource, rhi::ResourceState::ShaderRead);
      builder.reads(pass, deferredRecords[1], rhi::ResourceState::ShaderRead);
      builder.reads(pass, deferredRecords[2], rhi::ResourceState::ShaderRead);
    }
    if (gi.previousColor && sharedTemporalPrevious) {
      builder.reads(tracePass, *sharedTemporalPrevious, rhi::ResourceState::ShaderRead);
    }
    if (prevTraceTarget) {
      builder.reads(tracePass, *prevTraceTarget, rhi::ResourceState::ShaderRead);
    }
    builder.reads(compose, deferredRecords[0], rhi::ResourceState::ShaderRead);
    if (deferredGiVisibility) builder.reads(compose, *deferredGiVisibility, rhi::ResourceState::ShaderRead);
    builder.writes(tracePass, traceTarget, rhi::ResourceState::ColorAttachmentOutput);
    builder.reads(compose, traceTarget, rhi::ResourceState::ShaderRead);
    builder.writes(compose, composeTarget, rhi::ResourceState::ColorAttachmentOutput);
    const auto drawGi = [&, opaqueProbe, ambientOcclusion, environmentLighting](rhi::CommandList& cmd, bool composing) {
      const auto& input = *opaqueProbe->diffuseGi;
      auto& sampler = opaqueProbe->recordSampler;
      auto& linear = input.linearSampler ? *input.linearSampler : sampler;
      cmd.bindPipeline(composing ? input.compositionPipeline : input.tracePipeline);
      cmd.bindUniformBuffer(cameraUniformBuffer);
      cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
      cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
      const auto& hdrResolved = resolveHdr(0U, &hdrColorTarget);
      const auto& rec0 = resolveHdr(resolvedSurfaceRecordIdx, opaqueProbe->records[0]);
      const auto& rec1 = resolveHdr(resolvedShadingRecordIdx, opaqueProbe->records[1]);
      const auto& rec2 = resolveHdr(opaqueProbeResourceBase + 2U, opaqueProbe->records[2]);
      cmd.bindDepthTexture(1, depthTarget, sampler);
      cmd.bindTexture(2, hdrResolved, sampler);
      cmd.bindTexture(3, rec1, sampler);
      cmd.bindTexture(4, rec2, sampler);
      if (composing) {
        cmd.bindTexture(5, rec0, sampler);
        cmd.bindTexture(6, input.trace, sampler);
        std::uint32_t next = 7;
        if (ambientOcclusion) cmd.bindTexture(next++, ambientOcclusion->visibility, sampler);
        // Bind the resident DFG LUT for energy-conserving kD; unread when no environment is bound (ADR 0253 D5).
        if (environmentLighting) {
          cmd.bindTexture(next, environmentLighting->dfgLut, environmentLighting->dfgSampler);
        } else {
          cmd.bindTexture(next, rec0, sampler);
        }
      } else {
        cmd.bindTexture(5, (input.previousColor && sharedTemporalPrevious) ? *input.previousColor : hdrResolved, linear);
        cmd.bindTexture(6, input.previousTrace ? *input.previousTrace : hdrResolved, linear);
      }
      cmd.pushConstant(&input.constants, sizeof(input.constants));
      cmd.drawIndexed(3);
    };
    builder.setExecute(tracePass, [drawGi](rhi::CommandList& cmd) { drawGi(cmd, false); });
    builder.setExecute(compose, [drawGi](rhi::CommandList& cmd) { drawGi(cmd, true); });
    postResource = composeTarget;
    postResourceIndex = deferredGiResourceBase + 1U;
    postColor = &gi.composition;
    postIsPooledTransient = useHdrPool;
    transientHdrCandidates.push_back({postResourceIndex, std::nullopt, &gi.composition});
    bloomResourceBase += gi.previousTrace ? 3 : 2;
  }
  const auto specularGiResourceBase = bloomResourceBase;
  if (opaqueProbe && opaqueProbe->specularGi) {
    const auto& sg = *opaqueProbe->specularGi;
    const bool twoPassFilter = sg.twoPassFilter && (sg.prevSpecBuffer != nullptr && sg.prevVarianceBuffer != nullptr);
    std::optional<render_graph::ResourceHandle> specPrevRes;
    if (sg.prevSpecBuffer != nullptr) specPrevRes = builder.declareResource("specular_gi_history_prev");
    const auto specCurrRes = builder.declareResource("specular_gi_history_curr");
    std::optional<render_graph::ResourceHandle> specPrevVarRes;
    if (sg.prevVarianceBuffer != nullptr) specPrevVarRes = builder.declareResource("specular_gi_variance_prev");
    const auto specCurrVarRes = builder.declareResource("specular_gi_variance_curr");
    std::optional<render_graph::ResourceHandle> specFilter0OutRes;
    std::optional<render_graph::ResourceHandle> specFilter0VarRes;
    if (twoPassFilter) {
      specFilter0OutRes = builder.declareResource("specular_gi_filter0_out");
      specFilter0VarRes = builder.declareResource("specular_gi_filter0_var");
    }
    const auto specFilteredRes = builder.declareResource("specular_gi_filtered");
    const auto specComposeRes = builder.declareResource("specular_gi_composition");
    const std::size_t specInputIdx = postResourceIndex;
    const auto* inputColor = postColor;

    const auto specTracePass = builder.declarePass("specular_gi_trace");
    builder.reads(specTracePass, depthResource, rhi::ResourceState::ComputeShaderSampledRead);
    builder.reads(specTracePass, deferredRecords[1], rhi::ResourceState::ComputeShaderSampledRead);
    builder.reads(specTracePass, deferredRecords[2], rhi::ResourceState::ComputeShaderSampledRead);
    builder.reads(specTracePass, postResource, rhi::ResourceState::ComputeShaderSampledRead);
    if (sharedTemporalPrevious) {
      builder.reads(specTracePass, *sharedTemporalPrevious, rhi::ResourceState::ComputeShaderSampledRead);
    }
    if (motionVectorsRes) {
      builder.reads(specTracePass, *motionVectorsRes, rhi::ResourceState::ComputeShaderSampledRead);
    }
    if (specPrevRes) builder.reads(specTracePass, *specPrevRes, rhi::ResourceState::ComputeShaderRead);
    if (specPrevVarRes) builder.reads(specTracePass, *specPrevVarRes, rhi::ResourceState::ComputeShaderRead);
    if (pwBomRes) builder.reads(specTracePass, *pwBomRes, rhi::ResourceState::ComputeShaderRead);
    if (pwRomaRes) builder.reads(specTracePass, *pwRomaRes, rhi::ResourceState::ComputeShaderRead);
    if (pwSurfaceLitRes) builder.reads(specTracePass, *pwSurfaceLitRes, rhi::ResourceState::ComputeShaderRead);
    if (pwCurrProbeRes) builder.reads(specTracePass, *pwCurrProbeRes, rhi::ResourceState::ComputeShaderRead);
    builder.writes(specTracePass, specCurrRes, rhi::ResourceState::ComputeShaderWrite);
    builder.writes(specTracePass, specCurrVarRes, rhi::ResourceState::ComputeShaderWrite);
    builder.setExecute(specTracePass, [&, opaqueProbe, temporal, specInputIdx, inputColor, runMotionVectors,
                                       hasSharedPrev = sharedTemporalPrevious.has_value()](rhi::CommandList& cmd) {
      const auto& s = *opaqueProbe->specularGi;
      const auto* pw = opaqueProbe->probeWorldGi;
      const bool hasWorldCache = pw != nullptr && pw->useSurfaceCache && pw->columnOffsetsBuffer != nullptr &&
                                 pw->surfaceStaticBuffer != nullptr && pw->surfaceLitBuffer != nullptr;
      auto& sampler = opaqueProbe->recordSampler;
      const auto& srcColor = resolveHdr(specInputIdx, inputColor);
      cmd.bindComputePipeline(s.tracePipeline);
      cmd.bindComputeDepthTexture(0, depthTarget, sampler);
      cmd.bindComputeTexture(1, resolveHdr(resolvedShadingRecordIdx, opaqueProbe->records[1]), sampler);
      cmd.bindComputeTexture(2, resolveHdr(opaqueProbeResourceBase + 2U, opaqueProbe->records[2]), sampler);
      cmd.bindComputeTexture(3, srcColor, sampler);
      cmd.bindComputeTexture(4, (hasSharedPrev && temporal && temporal->previous) ? *temporal->previous : srcColor,
                             s.linearSampler);
      cmd.bindComputeStorageBuffer(5, s.paramsBuffer);
      cmd.bindComputeStorageBuffer(6, s.prevSpecBuffer ? *s.prevSpecBuffer : s.dummyUintBuffer);
      cmd.bindComputeStorageBuffer(7, s.currSpecBuffer);
      cmd.bindComputeStorageBuffer(8, hasWorldCache ? pw->paramsBuffer : s.dummyWorldParamsBuffer);
      cmd.bindComputeStorageBuffer(9, hasWorldCache ? pw->axisBuffer : s.dummyAxisBuffer);
      cmd.bindComputeStorageBuffer(10, hasWorldCache ? pw->bomBuffer : s.dummyUintBuffer);
      cmd.bindComputeStorageBuffer(11, hasWorldCache ? pw->romaBuffer : s.dummyUintBuffer);
      cmd.bindComputeStorageBuffer(12, hasWorldCache ? *pw->columnOffsetsBuffer : s.dummyUintBuffer);
      cmd.bindComputeStorageBuffer(13, hasWorldCache ? *pw->surfaceStaticBuffer : s.dummyUintBuffer);
      cmd.bindComputeStorageBuffer(14, hasWorldCache ? *pw->surfaceLitBuffer : s.dummyUintBuffer);
      cmd.bindComputeStorageBuffer(15, hasWorldCache ? pw->currProbeBuffer : s.dummySlotBuffer);
      cmd.bindComputeTexture(16, runMotionVectors ? opaqueProbe->motionVectors->target : srcColor, sampler);
      cmd.bindComputeStorageBuffer(17, s.prevVarianceBuffer ? *s.prevVarianceBuffer : s.dummyUintBuffer);
      cmd.bindComputeStorageBuffer(18, s.currVarianceBuffer);
      cmd.dispatch((s.halfExtent.width + 7U) / 8U, (s.halfExtent.height + 7U) / 8U, 1U);
    });

    // Spec 0335 / ADR 0369 D2: 2-pass variance-guided SVGF A-Trous reusing dead prevSpec/prevVar via SSA alias.
    if (twoPassFilter) {
      const auto specFilter0 = builder.declarePass("specular_gi_filter");
      builder.reads(specFilter0, depthResource, rhi::ResourceState::ComputeShaderSampledRead);
      builder.reads(specFilter0, deferredRecords[1], rhi::ResourceState::ComputeShaderSampledRead);
      builder.reads(specFilter0, specCurrRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(specFilter0, specCurrVarRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(specFilter0, *specFilter0OutRes, rhi::ResourceState::ComputeShaderWrite);
      builder.writes(specFilter0, *specFilter0VarRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(specFilter0, [&, opaqueProbe](rhi::CommandList& cmd) {
        const auto& s = *opaqueProbe->specularGi;
        auto& sampler = opaqueProbe->recordSampler;
        const SpecularFilterPush push{.stepSize = 1U, .passIndex = 0U, .flags = 0U, .pad = 0U};
        cmd.bindComputePipeline(s.filterPipeline);
        cmd.bindComputeDepthTexture(0, depthTarget, sampler);
        cmd.bindComputeTexture(1, resolveHdr(resolvedShadingRecordIdx, opaqueProbe->records[1]), sampler);
        cmd.bindComputeStorageBuffer(2, s.paramsBuffer);
        cmd.bindComputeStorageBuffer(3, s.currSpecBuffer);
        cmd.bindComputeStorageBuffer(4, *s.prevSpecBuffer);
        cmd.bindComputeStorageBuffer(5, s.currVarianceBuffer);
        cmd.bindComputeStorageBuffer(6, *s.prevVarianceBuffer);
        cmd.pushComputeConstant(&push, sizeof(push));
        cmd.dispatch((s.halfExtent.width + 7U) / 8U, (s.halfExtent.height + 7U) / 8U, 1U);
      });

      const auto specFilter1 = builder.declarePass("specular_gi_filter_atrous");
      builder.reads(specFilter1, depthResource, rhi::ResourceState::ComputeShaderSampledRead);
      builder.reads(specFilter1, deferredRecords[1], rhi::ResourceState::ComputeShaderSampledRead);
      builder.reads(specFilter1, *specFilter0OutRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(specFilter1, *specFilter0VarRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(specFilter1, specFilteredRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(specFilter1, [&, opaqueProbe](rhi::CommandList& cmd) {
        const auto& s = *opaqueProbe->specularGi;
        auto& sampler = opaqueProbe->recordSampler;
        const SpecularFilterPush push{.stepSize = 2U, .passIndex = 1U, .flags = 0U, .pad = 0U};
        cmd.bindComputePipeline(s.filterPipeline);
        cmd.bindComputeDepthTexture(0, depthTarget, sampler);
        cmd.bindComputeTexture(1, resolveHdr(resolvedShadingRecordIdx, opaqueProbe->records[1]), sampler);
        cmd.bindComputeStorageBuffer(2, s.paramsBuffer);
        cmd.bindComputeStorageBuffer(3, *s.prevSpecBuffer);
        cmd.bindComputeStorageBuffer(4, s.filteredSpecBuffer);
        cmd.bindComputeStorageBuffer(5, *s.prevVarianceBuffer);
        cmd.bindComputeStorageBuffer(6, s.dummyUintBuffer);
        cmd.pushComputeConstant(&push, sizeof(push));
        cmd.dispatch((s.halfExtent.width + 7U) / 8U, (s.halfExtent.height + 7U) / 8U, 1U);
      });
    } else {
      const auto specFilterPass = builder.declarePass("specular_gi_filter");
      builder.reads(specFilterPass, depthResource, rhi::ResourceState::ComputeShaderSampledRead);
      builder.reads(specFilterPass, deferredRecords[1], rhi::ResourceState::ComputeShaderSampledRead);
      builder.reads(specFilterPass, specCurrRes, rhi::ResourceState::ComputeShaderRead);
      builder.reads(specFilterPass, specCurrVarRes, rhi::ResourceState::ComputeShaderRead);
      builder.writes(specFilterPass, specFilteredRes, rhi::ResourceState::ComputeShaderWrite);
      builder.setExecute(specFilterPass, [&, opaqueProbe](rhi::CommandList& cmd) {
        const auto& s = *opaqueProbe->specularGi;
        auto& sampler = opaqueProbe->recordSampler;
        // Single-pass SVGF runs Pass 0 with kSpecFilterFlagSkipVarWrite so dummyUintBuffer is never written OOB.
        const SpecularFilterPush push{.stepSize = 1U, .passIndex = 0U, .flags = 1U, .pad = 0U};
        cmd.bindComputePipeline(s.filterPipeline);
        cmd.bindComputeDepthTexture(0, depthTarget, sampler);
        cmd.bindComputeTexture(1, resolveHdr(resolvedShadingRecordIdx, opaqueProbe->records[1]), sampler);
        cmd.bindComputeStorageBuffer(2, s.paramsBuffer);
        cmd.bindComputeStorageBuffer(3, s.currSpecBuffer);
        cmd.bindComputeStorageBuffer(4, s.filteredSpecBuffer);
        cmd.bindComputeStorageBuffer(5, s.currVarianceBuffer);
        cmd.bindComputeStorageBuffer(6, s.dummyUintBuffer);
        cmd.pushComputeConstant(&push, sizeof(push));
        cmd.dispatch((s.halfExtent.width + 7U) / 8U, (s.halfExtent.height + 7U) / 8U, 1U);
      });
    }

    const auto specComposePass = builder.declarePass("specular_gi_compose");
    builder.reads(specComposePass, depthResource, rhi::ResourceState::ShaderRead);
    builder.reads(specComposePass, postResource, rhi::ResourceState::ShaderRead);
    builder.reads(specComposePass, deferredRecords[0], rhi::ResourceState::ShaderRead);
    builder.reads(specComposePass, deferredRecords[1], rhi::ResourceState::ShaderRead);
    builder.reads(specComposePass, deferredRecords[2], rhi::ResourceState::ShaderRead);
    if (deferredGiVisibility) builder.reads(specComposePass, *deferredGiVisibility, rhi::ResourceState::ShaderRead);
    builder.reads(specComposePass, specFilteredRes, rhi::ResourceState::FragmentStorageRead);
    builder.writes(specComposePass, specComposeRes, rhi::ResourceState::ColorAttachmentOutput);
    builder.setExecute(specComposePass, [&, opaqueProbe, ambientOcclusion, environmentLighting, blackSkyBackground,
                                         specInputIdx, inputColor, hasAoVis = deferredGiVisibility.has_value()](rhi::CommandList& cmd) {
      const auto& s = *opaqueProbe->specularGi;
      auto& sampler = opaqueProbe->recordSampler;
      const auto& rec0 = resolveHdr(resolvedSurfaceRecordIdx, opaqueProbe->records[0]);
      const auto& rec1 = resolveHdr(resolvedShadingRecordIdx, opaqueProbe->records[1]);
      const auto& rec2 = resolveHdr(opaqueProbeResourceBase + 2U, opaqueProbe->records[2]);
      const bool hasAo = ambientOcclusion != nullptr && hasAoVis && !opaqueProbe->aoReceivers.empty();
      const auto& envTex = environmentLighting ? environmentLighting->prefilteredEnvironment : s.fallbackBlackCube;
      const auto& envSmp = environmentLighting ? environmentLighting->environmentSampler : s.fallbackCubeSampler;
      cmd.bindPipeline(s.composePipeline);
      cmd.bindUniformBuffer(cameraUniformBuffer);
      cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
      cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
      cmd.bindDepthTexture(1, depthTarget, sampler);
      cmd.bindTexture(2, resolveHdr(specInputIdx, inputColor), sampler);
      cmd.bindTexture(3, rec0, sampler);
      cmd.bindTexture(4, rec1, sampler);
      cmd.bindTexture(5, rec2, sampler);
      cmd.bindTexture(6, envTex, envSmp);
      if (environmentLighting) {
        cmd.bindTexture(7, environmentLighting->dfgLut, environmentLighting->dfgSampler);
      } else {
        cmd.bindTexture(7, rec0, sampler);
      }
      if (hasAo) {
        cmd.bindTexture(8, ambientOcclusion->visibility, ambientOcclusion->sampler);
      } else {
        cmd.bindTexture(8, rec0, sampler);
      }
      cmd.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, s.filteredSpecBuffer);
      auto push = s.composePush;
      push.flagsAndDebug[0] = (environmentLighting != nullptr ? 1U : 0U) | (hasAo ? 2U : 0U) |
                              (blackSkyBackground ? 4U : 0U) | (s.composePush.flagsAndDebug[0] & 8U);
      cmd.pushConstant(&push, sizeof(push));
      cmd.drawIndexed(3);
    });

    const std::size_t specResCount = (sg.prevSpecBuffer != nullptr ? 1U : 0U) + 1U +
                                     (sg.prevVarianceBuffer != nullptr ? 1U : 0U) + 1U +
                                     (twoPassFilter ? 2U : 0U) + 2U;
    postResource = specComposeRes;
    postResourceIndex = specularGiResourceBase + (specResCount - 1U);
    postColor = &sg.composition;
    postIsPooledTransient = useHdrPool;
    transientHdrCandidates.push_back({postResourceIndex, std::nullopt, &sg.composition});
    bloomResourceBase += specResCount;
  }
  const auto decalResourceIndex = bloomResourceBase;
  if (projectedDecals) {
    ATLANTIS_CHECK_MSG(depthTarget.isSampleable(), "projected_decals requires a sampleable main depthTarget");
    const auto decalHdr = builder.declareResource("projected_decal_hdr");
    const auto decalPass = builder.declarePass("projected_decals");
    const bool decalInPlace = useHdrPool && postIsPooledTransient;
    if (decalInPlace) {
      builder.reads(decalPass, postResource);
    } else {
      builder.reads(decalPass, postResource, rhi::ResourceState::ShaderRead);
    }
    builder.reads(decalPass, depthResource, rhi::ResourceState::ShaderRead);
    builder.writes(decalPass, decalHdr, rhi::ResourceState::ColorAttachmentOutput);
    const std::size_t decalInputIdx = postResourceIndex;
    builder.setExecute(decalPass, [&, projectedDecals, decalInPlace, decalInputIdx, input = postColor](rhi::CommandList& cmd) {
      if (!decalInPlace) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
        ATL_PROFILE_GPU_SCOPE(cmd, "Projected decals HDR copy");
#endif
        cmd.bindPipeline(projectedDecals->copyPipeline);
        cmd.bindTexture(0, resolveHdr(decalInputIdx, input), projectedDecals->depthSampler);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        cmd.drawIndexed(3);
      }
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "Projected ground decals");
#endif
      drawStats.mainPassDrawCalls +=
          recordProjectedDecals(cmd, cameraUniformBuffer, depthTarget, *projectedDecals);
    });
    transientHdrCandidates.push_back(
        {decalResourceIndex, decalInPlace ? std::optional<std::size_t>{postResourceIndex} : std::nullopt,
         &projectedDecals->hdrTarget});
    ++bloomResourceBase;
    postResource = decalHdr;
    postResourceIndex = decalResourceIndex;
    postColor = &projectedDecals->hdrTarget;
    postIsPooledTransient = useHdrPool;
  }

  const auto waterResourceIndex = bloomResourceBase;
  if (waterSurfaces) {
    ATLANTIS_CHECK_MSG(depthTarget.isSampleable(), "water_surfaces requires a sampleable main depthTarget");
    const auto waterHdr = builder.declareResource("water_surface_hdr");
    const auto waterPass = builder.declarePass("water_surfaces");
    const bool waterHasProbe = opaqueProbe && opaqueProbe->probeWorldGi != nullptr;
    const bool waterHasSsr = opaqueProbe && opaqueProbe->specularGi != nullptr;
    const bool waterUseGi = (waterHasProbe || waterHasSsr) && waterSurfaces->waterGiPipeline != nullptr;
    builder.reads(waterPass, postResource, rhi::ResourceState::ShaderRead);
    builder.reads(waterPass, depthResource, rhi::ResourceState::ShaderRead);
    if (waterPlanarReflection) {
      builder.reads(waterPass, *waterPlanarReflection, rhi::ResourceState::ShaderRead);
    }
    if (waterUseGi && waterHasProbe && pwCurrProbeRes) {
      builder.reads(waterPass, *pwCurrProbeRes, rhi::ResourceState::FragmentStorageRead);
    }
    builder.writes(waterPass, waterHdr, rhi::ResourceState::ColorAttachmentOutput);
    const std::size_t waterInputIdx = postResourceIndex;
    builder.setExecute(waterPass, [&, waterSurfaces, planar, waterPlanarReflection, opaqueProbe, waterUseGi,
                                   waterHasProbe, waterHasSsr, blackSkyBackground, waterInputIdx,
                                   input = postColor](rhi::CommandList& cmd) {
      const auto& sceneHdr = resolveHdr(waterInputIdx, input);
      {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
        ATL_PROFILE_GPU_SCOPE(cmd, "Water surfaces HDR copy");
#endif
        cmd.bindPipeline(waterSurfaces->copyPipeline);
        cmd.bindTexture(0, sceneHdr, waterSurfaces->depthSampler);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        cmd.drawIndexed(3);
      }
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "Water surfaces");
#endif
      rhi::Buffer* giParams = nullptr;
      rhi::Buffer* giSlots = nullptr;
      std::uint32_t giFlags = 0U;
      if (waterUseGi) {
        if (waterHasProbe) {
          giParams = &opaqueProbe->probeWorldGi->paramsBuffer;
          giSlots = &opaqueProbe->probeWorldGi->currProbeBuffer;
          giFlags |= kWaterSurfaceFlagProbeGi;
        } else {
          giParams = &opaqueProbe->specularGi->dummyWorldParamsBuffer;
          giSlots = &opaqueProbe->specularGi->dummySlotBuffer;
        }
        if (waterHasSsr) giFlags |= kWaterSurfaceFlagSpecularGi;
        if (blackSkyBackground) giFlags |= kWaterSurfaceFlagBlackSky;
      }
      const rhi::HdrColorTarget* planarColor = waterPlanarReflection ? &planar->color : nullptr;
      const rhi::Sampler* planarSampler = waterPlanarReflection ? &planar->sampler : nullptr;
      drawStats.mainPassDrawCalls += recordWaterSurfaces(cmd, cameraUniformBuffer, sceneHdr, depthTarget, *waterSurfaces,
                                                         environmentLighting, giParams, giSlots, giFlags,
                                                         planarColor, planarSampler);
    });
    transientHdrCandidates.push_back({waterResourceIndex, std::nullopt, &waterSurfaces->hdrTarget});
    ++bloomResourceBase;
    postResource = waterHdr;
    postResourceIndex = waterResourceIndex;
    postColor = &waterSurfaces->hdrTarget;
    postIsPooledTransient = useHdrPool;
  }

  const VolumetricFogRenderInput* volumetricFog = params.volumetricFog;
  const std::size_t volFogResourceBase = bloomResourceBase;
  const bool volFogInPlacePooled = useHdrPool && postIsPooledTransient;
  const rhi::HdrColorTarget* volFogInputColor = postColor;
  const bool volFogHasPrevRes =
      volumetricFog != nullptr && volumetricFog->prevIncoming != rhi::ResourceState::Undefined;
  if (volumetricFog != nullptr) {
    ATLANTIS_CHECK_MSG(depthTarget.isSampleable(), "volumetric_fog requires a sampleable main depthTarget");
    std::optional<render_graph::ResourceHandle> volPrevRes;
    if (volFogHasPrevRes) volPrevRes = builder.declareResource("volumetric_fog_prev");
    const auto volCurrRes = builder.declareResource("volumetric_fog_curr");
    const auto volIntegRes = builder.declareResource("volumetric_fog_integrated");
    const auto volHdrRes = builder.declareResource("volumetric_fog_hdr");

    const auto volInjectPass = builder.declarePass("volumetric_fog_inject");
    builder.reads(volInjectPass, shadowMapResource, rhi::ResourceState::ComputeShaderSampledRead);
    if (opaqueProbeAtlas) builder.reads(volInjectPass, *opaqueProbeAtlas, rhi::ResourceState::ComputeShaderSampledRead);
    if (pwBomRes) builder.reads(volInjectPass, *pwBomRes, rhi::ResourceState::ComputeShaderRead);
    if (pwCurrProbeRes) builder.reads(volInjectPass, *pwCurrProbeRes, rhi::ResourceState::ComputeShaderRead);
    if (volPrevRes) builder.reads(volInjectPass, *volPrevRes, rhi::ResourceState::ComputeShaderRead);
    builder.writes(volInjectPass, volCurrRes, rhi::ResourceState::ComputeShaderWrite);
    builder.setExecute(volInjectPass, [&, volumetricFog, activeProbeWorldGi, localShadow](rhi::CommandList& cmd) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "Volumetric fog inject");
#endif
      const auto& vf = *volumetricFog;
      cmd.bindComputePipeline(vf.injectPipeline);
      cmd.bindComputeUniformBuffer(0, cameraUniformBuffer);
      cmd.bindComputeTexture(1, shadowMap, shadowMapSampler);
      if (localShadow) {
        cmd.bindComputeTexture(2, localShadow->atlas, localShadow->sampler);
      } else {
        cmd.bindComputeTexture(2, shadowMap, shadowMapSampler);
      }
      cmd.bindComputeStorageBuffer(3, vf.paramsBuffer);
      if (activeProbeWorldGi != nullptr) {
        cmd.bindComputeStorageBuffer(4, activeProbeWorldGi->paramsBuffer);
        cmd.bindComputeStorageBuffer(5, activeProbeWorldGi->currProbeBuffer);
      } else {
        cmd.bindComputeStorageBuffer(4, vf.dummyWorldParamsBuffer);
        cmd.bindComputeStorageBuffer(5, vf.dummyWorldSlotBuffer);
      }
      cmd.bindComputeStorageBuffer(6, vf.prevScatteringBuffer);
      cmd.bindComputeStorageBuffer(7, vf.currScatteringBuffer);
      cmd.bindComputeStorageBuffer(8, (activeProbeWorldGi != nullptr && activeProbeWorldGi->useSurfaceCache)
                                          ? activeProbeWorldGi->bomBuffer
                                          : vf.dummyWorldSlotBuffer);
      cmd.dispatch((vf.gridX + 7U) / 8U, (vf.gridY + 7U) / 8U, vf.gridZ);
    });

    const auto volIntegratePass = builder.declarePass("volumetric_fog_integrate");
    builder.reads(volIntegratePass, volCurrRes, rhi::ResourceState::ComputeShaderRead);
    builder.writes(volIntegratePass, volIntegRes, rhi::ResourceState::ComputeShaderWrite);
    builder.setExecute(volIntegratePass, [volumetricFog](rhi::CommandList& cmd) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "Volumetric fog integrate");
#endif
      const auto& vf = *volumetricFog;
      cmd.bindComputePipeline(vf.integratePipeline);
      cmd.bindComputeStorageBuffer(0, vf.paramsBuffer);
      cmd.bindComputeStorageBuffer(1, vf.currScatteringBuffer);
      cmd.bindComputeStorageBuffer(2, vf.integratedBuffer);
      cmd.dispatch((vf.gridX + 7U) / 8U, (vf.gridY + 7U) / 8U, 1U);
    });

    const auto volComposePass = builder.declarePass("volumetric_fog_compose");
    // Untagged read establishes in-place AttachmentLoad::Load handoff onto postColor (ADR 0383 D3).
    builder.reads(volComposePass, postResource);
    builder.reads(volComposePass, depthResource, rhi::ResourceState::ShaderRead);
    builder.reads(volComposePass, volIntegRes, rhi::ResourceState::FragmentStorageRead);
    builder.writes(volComposePass, volHdrRes, rhi::ResourceState::ColorAttachmentOutput);
    builder.setExecute(volComposePass, [&, volumetricFog](rhi::CommandList& cmd) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "Volumetric fog compose");
#endif
      const auto& vf = *volumetricFog;
      cmd.bindPipeline(vf.composePipeline);
      cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
      cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
      cmd.bindDepthTexture(0, depthTarget, vf.depthSampler);
      cmd.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, vf.integratedBuffer);
      cmd.pushConstant(&vf.composePush, sizeof(vf.composePush));
      cmd.drawIndexed(3);
    });

    const std::size_t volResCount = (volFogHasPrevRes ? 1U : 0U) + 3U;
    const std::size_t volHdrIdx = volFogResourceBase + (volResCount - 1U);
    if (volFogInPlacePooled) {
      transientHdrCandidates.push_back(
          {volHdrIdx, std::optional<std::size_t>{postResourceIndex}, const_cast<rhi::HdrColorTarget*>(volFogInputColor)});
    }
    postResource = volHdrRes;
    postResourceIndex = volHdrIdx;
    bloomResourceBase += volResCount;
  }

  const auto temporalResourceBase = bloomResourceBase;
  if (temporal) {
    const auto next = builder.declareResource("taa_history_next");
    const auto resolve = builder.declarePass("taa_resolve");
    builder.reads(resolve, postResource, rhi::ResourceState::ShaderRead);
    builder.reads(resolve, depthResource, rhi::ResourceState::ShaderRead);
    if (sharedTemporalPrevious) {
      builder.reads(resolve, *sharedTemporalPrevious, rhi::ResourceState::ShaderRead);
    }
    if (motionVectorsRes) {
      builder.reads(resolve, *motionVectorsRes, rhi::ResourceState::ShaderRead);
    }
    builder.writes(resolve, next, rhi::ResourceState::ColorAttachmentOutput);
    const std::size_t taaInputIdx = postResourceIndex;
    builder.setExecute(resolve, [&, temporal, opaqueProbe, taaInputIdx, input = postColor,
                                 runMotionVectors](rhi::CommandList& cmd) {
      const auto& curInput = resolveHdr(taaInputIdx, input);
      cmd.bindPipeline(temporal->resolve);
      cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
      cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
      cmd.bindTexture(0, curInput, temporal->point);
      cmd.bindDepthTexture(1, depthTarget, temporal->point);
      cmd.bindTexture(2, temporal->previous ? *temporal->previous : curInput, temporal->linear);
      cmd.bindTexture(3, runMotionVectors ? opaqueProbe->motionVectors->target : curInput, temporal->point);
      cmd.pushConstant(&temporal->constants, sizeof(temporal->constants));
      cmd.drawIndexed(3);
    });
    ++bloomResourceBase;
    postResource = next;
    postResourceIndex = temporalResourceBase;
    postColor = &temporal->next;
    postIsPooledTransient = false;  // Persistent TAA history must never be mutated in-place.
  }

  const auto depthOfFieldResource = bloomResourceBase;
  if (depthOfField) {
    const auto blurred = builder.declareResource("dof_hdr");
    const auto gather = builder.declarePass("depth_of_field");
    builder.reads(gather, postResource, rhi::ResourceState::ShaderRead);
    builder.reads(gather, depthResource, rhi::ResourceState::ShaderRead);
    builder.writes(gather, blurred, rhi::ResourceState::ColorAttachmentOutput);
    const std::size_t dofInputIdx = postResourceIndex;
    builder.setExecute(gather, [&, depthOfField, dofInputIdx, input = postColor](rhi::CommandList& cmd) {
      cmd.bindPipeline(depthOfField->gather);
      cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
      cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
      cmd.bindTexture(0, resolveHdr(dofInputIdx, input), depthOfField->point);
      cmd.bindDepthTexture(1, depthTarget, depthOfField->point);
      cmd.pushConstant(&depthOfField->constants, sizeof(depthOfField->constants));
      cmd.drawIndexed(3);
    });
    transientHdrCandidates.push_back({depthOfFieldResource, std::nullopt, &depthOfField->color});
    ++bloomResourceBase;
    postResource = blurred;
    postResourceIndex = depthOfFieldResource;
    postColor = &depthOfField->color;
    postIsPooledTransient = useHdrPool;
  }

  const auto deferredBlendResource = bloomResourceBase;
  if (opaqueProbe && opaqueProbe->blendTarget) {
    const auto afterBlend = builder.declareResource("deferred_blend_hdr");
    const auto blend = builder.declarePass("DeferredBlend");
    const bool deferredBlendInPlace = useHdrPool && postIsPooledTransient;
    if (deferredBlendInPlace) {
      builder.reads(blend, postResource);
    } else {
      builder.reads(blend, postResource, rhi::ResourceState::ShaderRead);
    }
    builder.reads(blend, depthResource, rhi::ResourceState::DepthAttachmentReadOnly);
    builder.reads(blend, shadowMapResource, rhi::ResourceState::ShaderRead);
    if (opaqueProbeAtlas) builder.reads(blend, *opaqueProbeAtlas, rhi::ResourceState::ShaderRead);
    if (deferredBlendReflection) builder.reads(blend, *deferredBlendReflection, rhi::ResourceState::ShaderRead);
    if (pwCurrProbeRes && (!opaqueProbe->blendGiPipelines.empty() ||
                           (vfxParticles != nullptr && vfxParticles->hasBlendPassVfx()))) {
      builder.reads(blend, *pwCurrProbeRes, rhi::ResourceState::FragmentStorageRead);
    }
    builder.writes(blend, afterBlend, rhi::ResourceState::ColorAttachmentOutput);
    auto& copy = temporal ? temporal->composite : *opaqueProbe->blendCopy;
    auto& sampler = temporal ? temporal->point : opaqueProbe->recordSampler;
    const std::size_t blendInputIdx = postResourceIndex;
    builder.setExecute(blend, [&, drawBlends, deferredBlendInPlace, blendInputIdx, input = postColor, copy = &copy,
                               sampler = &sampler](rhi::CommandList& cmd) {
      if (!deferredBlendInPlace) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
        ATL_PROFILE_GPU_SCOPE(cmd, "Deferred HDR copy");
#endif
        cmd.bindPipeline(*copy);
        cmd.bindTexture(0, resolveHdr(blendInputIdx, input), *sampler);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        cmd.drawIndexed(3);
      }
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "Deferred transparent draws");
#endif
      drawBlends(cmd);
    });
    transientHdrCandidates.push_back(
        {deferredBlendResource, deferredBlendInPlace ? std::optional<std::size_t>{postResourceIndex} : std::nullopt,
         opaqueProbe->blendTarget});
    postResource = afterBlend;
    postResourceIndex = deferredBlendResource;
    postColor = opaqueProbe->blendTarget;
    postIsPooledTransient = useHdrPool;
    ++bloomResourceBase;
  }

  const bool hasTransparentDraw =
      std::ranges::any_of(drawOrder, [&](auto index) { return isBlended(drawItems[index]); }) ||
      (vfxParticles != nullptr && vfxParticles->hasBlendPassVfx());
  const bool waterBlendContinuation =
      !opaqueProbe && waterSurfaces != nullptr && hasTransparentDraw &&
      waterSurfaces->blendContinuation != nullptr && waterSurfaces->blendCopyPipeline != nullptr &&
      !(temporal && temporal->composition) && !(depthOfField && depthOfField->continuation);
  const bool decalBlendContinuation =
      !opaqueProbe && !waterBlendContinuation && projectedDecals != nullptr && hasTransparentDraw &&
      projectedDecals->blendContinuation != nullptr && projectedDecals->blendCopyPipeline != nullptr &&
      !(temporal && temporal->composition) && !(depthOfField && depthOfField->continuation);
  auto* blendTarget = temporal && temporal->composition ? temporal->composition
      : depthOfField && depthOfField->continuation ? depthOfField->continuation
      : waterBlendContinuation ? waterSurfaces->blendContinuation
      : decalBlendContinuation ? projectedDecals->blendContinuation
      : nullptr;
  const auto blendResource = bloomResourceBase;
  if (blendTarget) {
    const char* passName = depthOfField && depthOfField->continuation ? "dof_blended_composite"
                         : temporal && temporal->composition        ? "taa_blended_composite"
                         : waterBlendContinuation                     ? "water_blended_composite"
                                                                      : "decal_blended_composite";
    const char* resName = depthOfField && depthOfField->continuation ? "dof_composed_hdr"
                        : temporal && temporal->composition        ? "taa_composed_hdr"
                        : waterBlendContinuation                     ? "water_composed_hdr"
                                                                     : "decal_composed_hdr";
    const auto composite = builder.declarePass(passName);
    const auto composed = builder.declareResource(resName);
    auto* copy = temporal && temporal->composition ? &temporal->composite
               : depthOfField && depthOfField->continuation ? depthOfField->copy
               : waterBlendContinuation ? waterSurfaces->blendCopyPipeline
                                        : projectedDecals->blendCopyPipeline;
    auto* point = temporal && temporal->composition ? &temporal->point
                : depthOfField && depthOfField->continuation ? &depthOfField->point
                : waterBlendContinuation ? &waterSurfaces->depthSampler
                                         : &projectedDecals->depthSampler;
    const bool latePostBlendContinuation = waterBlendContinuation || decalBlendContinuation;
    const bool lateBlendInPlace = useHdrPool && postIsPooledTransient;
    if (lateBlendInPlace) {
      builder.reads(composite, postResource);
    } else {
      builder.reads(composite, postResource, rhi::ResourceState::ShaderRead);
    }
    builder.reads(composite, depthResource, rhi::ResourceState::DepthAttachmentReadOnly);
    builder.reads(composite, shadowMapResource, rhi::ResourceState::ShaderRead);
    if (latePostBlendContinuation && opaqueProbeAtlas) {
      builder.reads(composite, *opaqueProbeAtlas, rhi::ResourceState::ShaderRead);
    }
    if (latePostBlendContinuation && forwardPlanarReflection) {
      builder.reads(composite, *forwardPlanarReflection, rhi::ResourceState::ShaderRead);
    }
    if (!opaqueProbe && pwCurrProbeRes && !activeProbeGiPipelines.empty()) {
      builder.reads(composite, *pwCurrProbeRes, rhi::ResourceState::FragmentStorageRead);
    }
    builder.writes(composite, composed, rhi::ResourceState::ColorAttachmentOutput);
    const std::size_t compInputIdx = postResourceIndex;
    builder.setExecute(composite, [&, copy, point, lateBlendInPlace, compInputIdx, input = postColor,
                                   drawBlends](rhi::CommandList& cmd) {
      if (!lateBlendInPlace) {
        cmd.bindPipeline(*copy);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        cmd.bindTexture(0, resolveHdr(compInputIdx, input), *point);
        cmd.drawIndexed(3);
      }
      drawBlends(cmd);
    });
    transientHdrCandidates.push_back(
        {blendResource, lateBlendInPlace ? std::optional<std::size_t>{postResourceIndex} : std::nullopt, blendTarget});
    ++bloomResourceBase;
    postResource = composed;
    postResourceIndex = blendResource;
    postColor = blendTarget;
    postIsPooledTransient = useHdrPool;
  }

  // Spec 0285 R3 / ADR 0322 D3: optional post-transparent Depth Soft Particles & Soft Ribbons pass.
  // Omitted completely (0 B, 0 passes) unless vfxParticles->hasSoftVfx() is true.
  const bool runSoftVfx = vfxParticles != nullptr && vfxParticles->hasSoftVfx();
  const auto vfxSoftResource = bloomResourceBase;
  if (runSoftVfx) {
    ATLANTIS_CHECK_MSG(depthTarget.isSampleable(), "vfx_soft_particles requires a sampleable main depthTarget");
    ATLANTIS_CHECK_MSG(vfxParticles->softHdrTarget != nullptr && vfxParticles->softCopyPipeline != nullptr &&
                       vfxParticles->depthSampler != nullptr,
                       "vfx_soft_particles requires softHdrTarget, softCopyPipeline, and depthSampler");
    const auto softHdr = builder.declareResource("vfx_soft_hdr");
    const auto softPass = builder.declarePass("vfx_soft_particles");
    const bool softInPlace = useHdrPool && postIsPooledTransient;
    if (softInPlace) {
      builder.reads(softPass, postResource);
    } else {
      builder.reads(softPass, postResource, rhi::ResourceState::ShaderRead);
    }
    builder.reads(softPass, depthResource, rhi::ResourceState::ShaderRead);
    if (pwCurrProbeRes) {
      builder.reads(softPass, *pwCurrProbeRes, rhi::ResourceState::FragmentStorageRead);
    }
    builder.writes(softPass, softHdr, rhi::ResourceState::ColorAttachmentOutput);
    const std::size_t softInputIdx = postResourceIndex;
    builder.setExecute(softPass, [&, vfxParticles, opaqueProbe, softInPlace, softInputIdx, input = postColor](rhi::CommandList& cmd) {
      if (!softInPlace) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
        ATL_PROFILE_GPU_SCOPE(cmd, "VFX soft HDR copy");
#endif
        cmd.bindPipeline(*vfxParticles->softCopyPipeline);
        cmd.bindTexture(0, resolveHdr(softInputIdx, input), *vfxParticles->depthSampler);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        cmd.drawIndexed(3);
      }
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "VFX soft particles & ribbons");
#endif
      rhi::Buffer* const giParams =
          (opaqueProbe && opaqueProbe->probeWorldGi) ? &opaqueProbe->probeWorldGi->paramsBuffer : nullptr;
      rhi::Buffer* const giSlots =
          (opaqueProbe && opaqueProbe->probeWorldGi) ? &opaqueProbe->probeWorldGi->currProbeBuffer : nullptr;
      drawStats.mainPassDrawCalls +=
          recordVfxSoftPass(cmd, cameraUniformBuffer, depthTarget, *vfxParticles, giParams, giSlots);
    });
    transientHdrCandidates.push_back(
        {vfxSoftResource, softInPlace ? std::optional<std::size_t>{postResourceIndex} : std::nullopt,
         vfxParticles->softHdrTarget});
    ++bloomResourceBase;
    postResource = softHdr;
    postResourceIndex = vfxSoftResource;
    postColor = vfxParticles->softHdrTarget;
    postIsPooledTransient = useHdrPool;
  }

  // Spec 0291 R4 / Spec 0292 R2 / Spec 0302 R2 / ADR 0328-0329, 0337: optional GPU Compute particle
  // simulation + alive-list compaction + vkCmdDrawIndexedIndirect (0 B, 0 passes when unused).
  const bool runGpuVfx = vfxParticles != nullptr && vfxParticles->hasGpuComputeVfx();
  const bool migrateGpuState =
      runGpuVfx && vfxParticles->gpuPrevStateBuffer != nullptr && vfxParticles->gpuStateMigrateBytes > 0U;
  const auto vfxGpuResourceBase = bloomResourceBase;
  if (runGpuVfx) {
    ATLANTIS_CHECK_MSG(depthTarget.isSampleable(), "vfx_gpu_sim requires a sampleable main depthTarget");
    const auto gpuStateRes = builder.declareResource("vfx_gpu_state");
    const auto gpuInstRes = builder.declareResource("vfx_gpu_instances");
    const auto gpuHdr = builder.declareResource("vfx_gpu_hdr");
    const auto gpuIndirectResetRes = builder.declareResource("vfx_gpu_indirect_reset");
    const auto gpuIndirectRes = builder.declareResource("vfx_gpu_indirect");
    std::optional<atlantis::render_graph::ResourceHandle> gpuPrevStateRes;
    std::optional<atlantis::render_graph::ResourceHandle> gpuStateMigrateDstRes;
    if (migrateGpuState) {
      gpuPrevStateRes = builder.declareResource("vfx_gpu_prev_state");
      gpuStateMigrateDstRes = builder.declareResource("vfx_gpu_state_migrate_dst");
    }

    const auto gpuResetPass = builder.declarePass("vfx_gpu_indirect_reset");
    builder.writes(gpuResetPass, gpuIndirectResetRes, rhi::ResourceState::TransferDestination);
    if (migrateGpuState) {
      builder.reads(gpuResetPass, *gpuPrevStateRes, rhi::ResourceState::TransferSource);
      builder.writes(gpuResetPass, *gpuStateMigrateDstRes, rhi::ResourceState::TransferDestination);
    }
    builder.setExecute(gpuResetPass, [vfxParticles, migrateGpuState](rhi::CommandList& cmd) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "VFX GPU indirect reset");
#endif
      cmd.copyBuffer(*vfxParticles->gpuIndirectInitBuffer, *vfxParticles->gpuIndirectBuffer,
                     vfxParticles->gpuIndirectResetBytes);
      if (migrateGpuState) {
        cmd.copyBuffer(*vfxParticles->gpuPrevStateBuffer, *vfxParticles->gpuStateBuffer,
                       vfxParticles->gpuStateMigrateBytes);
      }
    });

    const auto gpuSimPass = builder.declarePass("vfx_gpu_sim");
    builder.reads(gpuSimPass, depthResource, rhi::ResourceState::ComputeShaderSampledRead);
    builder.reads(gpuSimPass, gpuIndirectResetRes);
    if (migrateGpuState) {
      builder.reads(gpuSimPass, *gpuStateMigrateDstRes);
    }
    builder.writes(gpuSimPass, gpuStateRes, rhi::ResourceState::ComputeShaderWrite);
    builder.writes(gpuSimPass, gpuInstRes, rhi::ResourceState::ComputeShaderWrite);
    builder.writes(gpuSimPass, gpuIndirectRes, rhi::ResourceState::ComputeShaderWrite);
    builder.setExecute(gpuSimPass, [&, vfxParticles](rhi::CommandList& cmd) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "VFX GPU compute simulation");
#endif
      recordVfxGpuSimPass(cmd, cameraUniformBuffer, depthTarget, *vfxParticles);
    });

    const auto gpuDrawPass = builder.declarePass("vfx_gpu_particles");
    const bool gpuVfxInPlace = useHdrPool && postIsPooledTransient;
    if (gpuVfxInPlace) {
      builder.reads(gpuDrawPass, postResource);
    } else {
      builder.reads(gpuDrawPass, postResource, rhi::ResourceState::ShaderRead);
    }
    builder.reads(gpuDrawPass, depthResource, rhi::ResourceState::DepthAttachmentReadOnly);
    builder.reads(gpuDrawPass, gpuInstRes, rhi::ResourceState::VertexStorageRead);
    builder.reads(gpuDrawPass, gpuIndirectRes, rhi::ResourceState::IndirectArgumentRead);
    if (pwCurrProbeRes) {
      builder.reads(gpuDrawPass, *pwCurrProbeRes, rhi::ResourceState::FragmentStorageRead);
    }
    builder.writes(gpuDrawPass, gpuHdr, rhi::ResourceState::ColorAttachmentOutput);
    const std::size_t gpuInputIdx = postResourceIndex;
    builder.setExecute(gpuDrawPass, [&, vfxParticles, opaqueProbe, gpuVfxInPlace, gpuInputIdx, input = postColor](rhi::CommandList& cmd) {
      if (!gpuVfxInPlace) {
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
        ATL_PROFILE_GPU_SCOPE(cmd, "VFX GPU HDR copy");
#endif
        cmd.bindPipeline(*vfxParticles->gpuCopyPipeline);
        cmd.bindTexture(0, resolveHdr(gpuInputIdx, input), *vfxParticles->depthSampler);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        cmd.drawIndexed(3);
      }
#if defined(ATLANTIS_PROFILING) || defined(ATLANTIS_GPU_MARKERS)
      ATL_PROFILE_GPU_SCOPE(cmd, "VFX GPU indirect particles");
#endif
      rhi::Buffer* const giParams =
          (opaqueProbe && opaqueProbe->probeWorldGi) ? &opaqueProbe->probeWorldGi->paramsBuffer : nullptr;
      rhi::Buffer* const giSlots =
          (opaqueProbe && opaqueProbe->probeWorldGi) ? &opaqueProbe->probeWorldGi->currProbeBuffer : nullptr;
      drawStats.mainPassDrawCalls +=
          recordVfxGpuDrawPass(cmd, cameraUniformBuffer, *vfxParticles, giParams, giSlots);
    });
    transientHdrCandidates.push_back(
        {vfxGpuResourceBase + 2U, gpuVfxInPlace ? std::optional<std::size_t>{postResourceIndex} : std::nullopt,
         vfxParticles->gpuHdrTarget});
    bloomResourceBase += migrateGpuState ? 7U : 5U;
    postResource = gpuHdr;
    postResourceIndex = vfxGpuResourceBase + 2U;
    postColor = vfxParticles->gpuHdrTarget;
    postIsPooledTransient = useHdrPool;
  }

  // Plan 0044 Milestone 2 (ADR-0092): bloom's twelve-pass chain --
  // D1..D6 (downsample, D1 carries bright-pass + firefly weight), then
  // U5..U1 (upsample, tent + add), then composite. With bloom off,
  // none of these exists and the output transform reads the HDR target
  // directly (the existing-golden path). P7: the output transform
  // pipeline is the same in both cases; only what it reads changes.
  std::vector<atlantis::render_graph::ResourceHandle> bloomDownRes;
  std::vector<atlantis::render_graph::ResourceHandle> bloomUpRes;
  atlantis::render_graph::ResourceHandle bloomCompositeRes{};
  const std::size_t bloomCompositeResourceIndex = bloomResourceBase + 2 * kBloomLevelCount - 1;
  const std::size_t bloomInputIdx = postResourceIndex;
  if (bloomOn) {
    for (std::size_t i = 0; i < kBloomLevelCount; ++i)
      bloomDownRes.push_back(builder.declareResource("bloom_d" + std::to_string(i + 1)));
    for (std::size_t i = 0; i < kBloomLevelCount - 1; ++i)
      bloomUpRes.push_back(builder.declareResource("bloom_u" + std::to_string(i + 1)));
    bloomCompositeRes = builder.declareResource("bloom_composite");
    transientHdrCandidates.push_back(
        {bloomCompositeResourceIndex, std::nullopt,
         bloom->targets.hasCompositeTarget() ? &bloom->targets.compositeTarget() : nullptr});

    // Downsample: D1 reads hdr; Dk reads D(k-1).
    for (std::size_t level = 0; level < kBloomLevelCount; ++level) {
      const auto pass = builder.declarePass("bloom_down_" + std::to_string(level + 1));
      if (level == 0)
        builder.reads(pass, postResource, atlantis::rhi::ResourceState::ShaderRead);
      else
        builder.reads(pass, bloomDownRes[level - 1], atlantis::rhi::ResourceState::ShaderRead);
      builder.writes(pass, bloomDownRes[level], atlantis::rhi::ResourceState::ColorAttachmentOutput);
      const bool isFirst = level == 0;
      const float thresholdValue = bloom->threshold;
      builder.setExecute(pass, [bloom, level, isFirst, thresholdValue, bloomInputIdx, postColor, &resolveHdr,
                                &fullscreenTriangleVertexBuffer,
                                &fullscreenTriangleIndexBuffer](atlantis::rhi::CommandList& cmd) {
        cmd.bindPipeline(*bloom->pipelines[kBloomFirstDownsamplePipeline + level]);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        // Source texel size: D1 reads the HDR extent; Dk reads D(k-1)'s.
        const float srcW = static_cast<float>(
            level == 0 ? bloom->targets.extent().width : bloomLevelExtents(bloom->targets.extent())[level - 1].width);
        const float srcH = static_cast<float>(
            level == 0 ? bloom->targets.extent().height : bloomLevelExtents(bloom->targets.extent())[level - 1].height);
        const BloomDownsamplePushConstants payload{{1.0f / srcW, 1.0f / srcH}, thresholdValue,
                                                    isFirst ? 1.0f : 0.0f};
        cmd.pushConstant(&payload, sizeof(payload));
        // Binding 0: the source texture. D1 reads the HDR target; Dk reads D(k-1).
        if (level == 0)
          cmd.bindTexture(0, resolveHdr(bloomInputIdx, postColor), bloom->targets.sampler());
        else
          cmd.bindTexture(0, bloom->targets.downsampleTarget(level - 1), bloom->targets.sampler());
        cmd.drawIndexed(3);
      });
    }

    // Upsample: U(k) reads D(k) + U(k+1); U5 reads D6 + D6 (bottom).
    for (std::size_t level = kBloomLevelCount - 1; level >= 1; --level) {
      const std::size_t uIdx = level - 1;
      const auto pass = builder.declarePass("bloom_up_" + std::to_string(level));
      builder.reads(pass, bloomDownRes[level - 1], atlantis::rhi::ResourceState::ShaderRead);
      if (level < kBloomLevelCount - 1)
        builder.reads(pass, bloomUpRes[uIdx + 1], atlantis::rhi::ResourceState::ShaderRead);
      else
        builder.reads(pass, bloomDownRes[level], atlantis::rhi::ResourceState::ShaderRead);
      builder.writes(pass, bloomUpRes[uIdx], atlantis::rhi::ResourceState::ColorAttachmentOutput);
      const float lowerW = static_cast<float>(bloomLevelExtents(bloom->targets.extent())[level].width);
      const float lowerH = static_cast<float>(bloomLevelExtents(bloom->targets.extent())[level].height);
      builder.setExecute(pass, [bloom, level, uIdx, lowerW, lowerH, &fullscreenTriangleVertexBuffer,
                                &fullscreenTriangleIndexBuffer](atlantis::rhi::CommandList& cmd) {
        cmd.bindPipeline(*bloom->pipelines[kBloomFirstUpsamplePipeline + uIdx]);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        const BloomUpsamplePushConstants payload{{1.0f / lowerW, 1.0f / lowerH}, {0.0f, 0.0f}};
        cmd.pushConstant(&payload, sizeof(payload));
        cmd.bindTexture(0, bloom->targets.downsampleTarget(level - 1), bloom->targets.sampler());
        if (level < kBloomLevelCount - 1)
          cmd.bindTexture(1, bloom->targets.upsampleTarget(uIdx + 1), bloom->targets.sampler());
        else
          cmd.bindTexture(1, bloom->targets.downsampleTarget(level), bloom->targets.sampler());
        cmd.drawIndexed(3);
      });
    }

    // Composite: hdr + strength * tent(U1) / 6.
    {
      const auto pass = builder.declarePass("bloom_composite");
      builder.reads(pass, postResource, atlantis::rhi::ResourceState::ShaderRead);
      builder.reads(pass, bloomUpRes[0], atlantis::rhi::ResourceState::ShaderRead);
      builder.writes(pass, bloomCompositeRes, atlantis::rhi::ResourceState::ColorAttachmentOutput);
      const float u1W = static_cast<float>(bloomLevelExtents(bloom->targets.extent())[0].width);
      const float u1H = static_cast<float>(bloomLevelExtents(bloom->targets.extent())[0].height);
      const float strengthValue = bloom->strength;
      builder.setExecute(pass, [bloom, u1W, u1H, strengthValue, bloomInputIdx, postColor, &resolveHdr,
                                &fullscreenTriangleVertexBuffer,
                                &fullscreenTriangleIndexBuffer](atlantis::rhi::CommandList& cmd) {
        cmd.bindPipeline(*bloom->pipelines[kBloomCompositePipeline]);
        cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
        cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
        const BloomCompositePushConstants payload{{1.0f / u1W, 1.0f / u1H}, strengthValue,
                                                    1.0f / static_cast<float>(kBloomLevelCount)};
        cmd.pushConstant(&payload, sizeof(payload));
        cmd.bindTexture(0, resolveHdr(bloomInputIdx, postColor), bloom->targets.sampler());
        cmd.bindTexture(1, bloom->targets.upsampleTarget(0), bloom->targets.sampler());
        cmd.drawIndexed(3);
      });
    }
  }

  const auto outputTransformPass = builder.declarePass("output_transform");
  if (bloomOn)
    builder.reads(outputTransformPass, bloomCompositeRes, atlantis::rhi::ResourceState::ShaderRead);
  else
    builder.reads(outputTransformPass, postResource, atlantis::rhi::ResourceState::ShaderRead);
  if (lookLut) {
    const auto table = builder.declareResource("camera_look_lut");
    builder.reads(outputTransformPass, table, rhi::ResourceState::ShaderRead);
  }
  builder.writes(outputTransformPass, finalColorResource, atlantis::rhi::ResourceState::ColorAttachmentOutput);
  const auto colorExtent = colorTarget.extent();
  const bool lensActive = lens != nullptr && lens->active();
  const std::array<float, 7> lensPayload =
      lensActive
          ? std::array<float, 7>{
                lens->vignetteIntensity * 3.0f,
                lens->vignetteSmoothness * 5.0f,
                (1.0f - lens->vignetteRoundness) * 6.0f + lens->vignetteRoundness,
                lens->vignetteRounded ? 1.0f : 0.0f,
                lens->chromaticAberrationIntensity * 0.05f,
                static_cast<float>(colorExtent.width),
                static_cast<float>(colorExtent.height),
            }
          : std::array<float, 7>{0.0f, 1.0f, 1.0f, 0.0f, 0.0f, static_cast<float>(colorExtent.width),
                                 static_cast<float>(colorExtent.height)};
  const std::size_t outputHdrIdx = bloomOn ? bloomCompositeResourceIndex : postResourceIndex;
  const rhi::HdrColorTarget* outputHdrFallback =
      bloomOn ? (bloom->targets.hasCompositeTarget() ? &bloom->targets.compositeTarget() : nullptr) : postColor;
  const FilmicOutput* filmicOutput = params.filmicOutput;
  const float filmicExposureMultiplier =
      filmicOutput
          ? computeExposureMultiplier(std::clamp(outputTransformExposureCompensationEv + filmicOutput->exposureBiasEv,
                                                 kExposureCompensationEvMin, kExposureCompensationEvMax))
          : exposureMultiplier;
  builder.setExecute(outputTransformPass, [outputHdrIdx, outputHdrFallback, &resolveHdr, &fullscreenTriangleVertexBuffer,
                                            &fullscreenTriangleIndexBuffer, &outputTransformPipeline,
                                            &outputTransformSampler, exposureMultiplier, filmicExposureMultiplier,
                                            shadowGrade, lookLut, filmicOutput, lensPayload](
                                               atlantis::rhi::CommandList& cmd) {
    auto& hdrInput = resolveHdr(outputHdrIdx, outputHdrFallback);
    if (filmicOutput) {
      cmd.bindPipeline(filmicOutput->pipeline);
      const std::array<float, 28> payload{
          filmicExposureMultiplier,
          shadowGrade ? shadowGrade->strength : 0.0f,
          shadowGrade ? shadowGrade->lower : 0.0f,
          shadowGrade ? shadowGrade->upper : 0.0f,
          lookLut ? lookLut->strength : 0.0f,
          lensPayload[0], lensPayload[1], lensPayload[2], lensPayload[3],
          lensPayload[4], lensPayload[5], lensPayload[6],
          filmicOutput->contrast,
          filmicOutput->saturation,
          filmicOutput->temperature,
          filmicOutput->tint,
          filmicOutput->liftRgb[0], filmicOutput->liftRgb[1], filmicOutput->liftRgb[2], 0.0f,
          1.0f / std::max(filmicOutput->gammaRgb[0], 0.01f),
          1.0f / std::max(filmicOutput->gammaRgb[1], 0.01f),
          1.0f / std::max(filmicOutput->gammaRgb[2], 0.01f), 0.0f,
          filmicOutput->gainRgb[0], filmicOutput->gainRgb[1], filmicOutput->gainRgb[2],
          filmicOutput->agxPunchy,
      };
      static_assert(sizeof(payload) == 112U);
      cmd.pushConstant(payload.data(), sizeof(payload));
      if (lookLut) {
        cmd.bindTexture(1, lookLut->texture, outputTransformSampler);
      } else {
        // Satisfy descriptor completeness for unused binding 1 when kApplyLookLut == false.
        cmd.bindTexture(1, hdrInput, outputTransformSampler);
      }
    } else if (lookLut) {
      cmd.bindPipeline(lookLut->pipeline);
      const std::array<float, 12> payload{
          exposureMultiplier,
          shadowGrade ? shadowGrade->strength : 0.0f,
          shadowGrade ? shadowGrade->lower : 0.0f,
          shadowGrade ? shadowGrade->upper : 0.0f,
          lookLut->strength,
          lensPayload[0], lensPayload[1], lensPayload[2], lensPayload[3],
          lensPayload[4], lensPayload[5], lensPayload[6],
      };
      cmd.pushConstant(payload.data(), sizeof(payload));
      cmd.bindTexture(1, lookLut->texture, outputTransformSampler);
    } else if (shadowGrade) {
      cmd.bindPipeline(*shadowGrade->pipeline);
      const std::array<float, 11> payload{
          exposureMultiplier,
          shadowGrade->strength, shadowGrade->lower, shadowGrade->upper,
          lensPayload[0], lensPayload[1], lensPayload[2], lensPayload[3],
          lensPayload[4], lensPayload[5], lensPayload[6],
      };
      cmd.pushConstant(payload.data(), sizeof(payload));
    } else {
      cmd.bindPipeline(outputTransformPipeline);
      const ExposurePushConstants payload{
          exposureMultiplier,
          lensPayload[0], lensPayload[1], lensPayload[2], lensPayload[3],
          lensPayload[4], lensPayload[5], lensPayload[6],
      };
      cmd.pushConstant(&payload, sizeof(payload));
    }
    cmd.bindVertexBuffer(fullscreenTriangleVertexBuffer);
    cmd.bindIndexBuffer(fullscreenTriangleIndexBuffer);
    cmd.bindTexture(0, hdrInput, outputTransformSampler);
    cmd.drawIndexed(3);
  });

  ATL_PROFILE_SCOPE("RenderGraph");
  auto compileResult = builder.compile();
  ATLANTIS_CHECK_MSG(compileResult.isOk(), "Renderer's fixed pass graph never fails to compile");

  // Spec 0330 / ADR 0364: assign transient full-res RGBA16F pool slots via RenderGraph lifetime coloring.
  std::unordered_set<std::size_t> inPlaceLoadResources;
  if (useHdrPool && !transientHdrCandidates.empty()) {
    const auto& compiled = compileResult.value();
    resolvedHdrTargets.assign(compiled.resourceCount(), nullptr);
    std::unordered_map<std::size_t, std::size_t> resToGroup;
    std::vector<render_graph::CompiledResourceLifetime> groupLifetimes;
    for (const auto& cand : transientHdrCandidates) {
      const auto lt = compiled.resourceLifetime(compiled.resourceAt(cand.resourceIndex));
      if (cand.inPlaceOfResourceIndex.has_value()) {
        if (const auto it = resToGroup.find(*cand.inPlaceOfResourceIndex); it != resToGroup.end()) {
          const std::size_t g = it->second;
          resToGroup[cand.resourceIndex] = g;
          if (lt.used) {
            if (!groupLifetimes[g].used) {
              groupLifetimes[g] = lt;
            } else {
              groupLifetimes[g].firstPass = std::min(groupLifetimes[g].firstPass, lt.firstPass);
              groupLifetimes[g].lastPass = std::max(groupLifetimes[g].lastPass, lt.lastPass);
            }
          }
          inPlaceLoadResources.insert(cand.resourceIndex);
          continue;
        }
      }
      const std::size_t g = groupLifetimes.size();
      resToGroup[cand.resourceIndex] = g;
      groupLifetimes.push_back(lt);
    }
    const auto slots = render_graph::assignTransientSlots(groupLifetimes);
    std::size_t maxSlot = 0U;
    for (std::size_t s : slots) maxSlot = std::max(maxSlot, s);
    const bool poolSufficient = maxSlot < params.transientHdrPool.size();
    ATLANTIS_CHECK_MSG(poolSufficient, "FrameRenderParams::transientHdrPool too small for RenderGraph peak demand");
    if (poolSufficient) {
      for (const auto& cand : transientHdrCandidates) {
        resolvedHdrTargets[cand.resourceIndex] = params.transientHdrPool[slots[resToGroup[cand.resourceIndex]]];
      }
    }
  }

  // Plan 0027 Milestone 9 (ADR-0072 D-4): 1.0f (max depth) is what makes
  // an empty shadowCasterDrawItems list and the first frame identical --
  // both leave the shadow map at its cleared, maximum-depth value, which
  // computeShadowFactor() (pbr_direct_lit.slang/pbr_ibl.slang) always
  // reads as "not occluded."
  std::vector<atlantis::render_graph::ResourceBinding> bindings{
      {.resource = compileResult.value().resourceAt(0),
       .colorClear = blackSkyBackground ? rhi::ClearColorValue{0, 0, 0, 1} : kBackgroundClearColor,
       .hdrColorTarget = &hdrColorTarget,
       .finalState = std::nullopt},
      {.resource = compileResult.value().resourceAt(1),
       .depthTexture = &depthTarget,
       .depthClear = 1.0f,
       .finalState = std::nullopt},
      {.resource = compileResult.value().resourceAt(2),
       .target = &colorTarget,
       .colorClear = kBackgroundClearColor,
       .finalState = finalColorState},
      {.resource = compileResult.value().resourceAt(3),
       .depthClear = 1.0f,
       .shadowMap = &shadowMap,
       .finalState = std::nullopt},
  };
  if (localShadow) {
    bindings.push_back({.resource = compileResult.value().resourceAt(4),
                        .depthClear = 1.0f, .shadowMap = &localShadow->atlas, .finalState = std::nullopt});
  }
  if (runFoliageScatter) {
    bindings.push_back({.resource = compileResult.value().resourceAt(foliageResourceBase + 0U),
                        .incomingState = rhi::ResourceState::Undefined,
                        .finalState = std::nullopt,
                        .buffer = &foliageScatter->indirectBuffer});
    bindings.push_back({.resource = compileResult.value().resourceAt(foliageResourceBase + 1U),
                        .incomingState = rhi::ResourceState::Undefined,
                        .finalState = std::nullopt,
                        .buffer = &foliageScatter->instanceBuffer});
    bindings.push_back({.resource = compileResult.value().resourceAt(foliageResourceBase + 2U),
                        .incomingState = rhi::ResourceState::TransferDestination,
                        .finalState = std::nullopt,
                        .buffer = &foliageScatter->indirectBuffer});
  }
  if (opaqueProbe) {
    for (std::size_t i = 0; i < opaqueProbe->records.size(); ++i) {
      bindings.push_back({.resource = compileResult.value().resourceAt(opaqueProbeResourceBase + i),
                          .colorClear = {0, 0, 0, 0}, .hdrColorTarget = opaqueProbe->records[i],
                          .finalState = std::nullopt});
    }
    if (terrainBaseBlendResourceIndex.has_value()) {
      bindings.push_back({.resource = compileResult.value().resourceAt(*terrainBaseBlendResourceIndex),
                          .hdrColorTarget = opaqueProbe->records[0],
                          .finalState = std::nullopt,
                          .load = rhi::AttachmentLoad::Load});
    }
    if (pbrDecalsResourceBase.has_value()) {
      const std::size_t base = *pbrDecalsResourceBase;
      for (std::size_t i = 0; i < 3U; ++i) {
        bindings.push_back({.resource = compileResult.value().resourceAt(base + i),
                            .colorClear = {0, 0, 0, 0},
                            .hdrColorTarget = deferredPbrDecals->dbufferTargets[i],
                            .finalState = std::nullopt});
      }
      bindings.push_back({.resource = compileResult.value().resourceAt(base + 3U),
                          .hdrColorTarget = opaqueProbe->records[0],
                          .finalState = std::nullopt,
                          .load = rhi::AttachmentLoad::Load});
      bindings.push_back({.resource = compileResult.value().resourceAt(base + 4U),
                          .colorClear = {0, 0, 0, 0},
                          .hdrColorTarget = deferredPbrDecals->dbufferTargets[0],
                          .finalState = std::nullopt});
    }
  }
  if (runMotionVectors) {
    bindings.push_back({.resource = compileResult.value().resourceAt(motionResourceIndex),
                        .colorClear = {-4.0f, -4.0f, 0.0f, 0.0f},
                        .hdrColorTarget = &opaqueProbe->motionVectors->target,
                        .finalState = std::nullopt});
  }
  if (schedulePlanarPass) {
    bindings.push_back({.resource = compileResult.value().resourceAt(reflectionResourceBase),
                        .colorClear = {-1, -1, -1, 0}, .hdrColorTarget = &planar->color, .finalState = std::nullopt});
    bindings.push_back({.resource = compileResult.value().resourceAt(reflectionResourceBase + 1),
                        .depthTexture = &planar->depth, .depthClear = 1.0f, .finalState = std::nullopt});
  }
  if (ambientOcclusion) {
    auto resource = aoResourceBase;
    if (ambientOcclusion->depth)
      bindings.push_back({.resource = compileResult.value().resourceAt(resource++),
                          .depthClear = 1.0f, .shadowMap = ambientOcclusion->depth, .finalState = std::nullopt});
    bindings.push_back({.resource = compileResult.value().resourceAt(resource++),
                        .target = &ambientOcclusion->halfVisibility, .finalState = std::nullopt});
    bindings.push_back({.resource = compileResult.value().resourceAt(resource++),
                        .target = &ambientOcclusion->visibility,
                        .incomingState = ambientOcclusion->deferredFullRes ? ambientOcclusion->visibilityIncoming
                                                                           : rhi::ResourceState::Undefined,
                        .finalState = ambientOcclusion->deferredFullRes
                                          ? std::optional<rhi::ResourceState>{rhi::ResourceState::ShaderRead}
                                          : std::nullopt});
    if (ambientOcclusion->deferredFullRes && ambientOcclusion->previousVisibility) {
      bindings.push_back({.resource = compileResult.value().resourceAt(resource++),
                          .target = ambientOcclusion->previousVisibility,
                          .incomingState = rhi::ResourceState::ShaderRead,
                          .finalState = std::nullopt});
    }
  }
  if (opaqueProbe && opaqueProbe->blendTarget) {
    bindings.push_back({.resource = compileResult.value().resourceAt(deferredBlendResource),
                        .hdrColorTarget = opaqueProbe->blendTarget, .finalState = std::nullopt});
  }
  if (diffuseGi) {
    const std::array images{&diffuseGi->response, &diffuseGi->fallback, &diffuseGi->trace, &diffuseGi->composition};
    for (std::size_t i = 0; i < images.size(); ++i) {
      bindings.push_back({.resource = compileResult.value().resourceAt(diffuseGiResourceBase + i),
                          .colorClear = {0, 0, 0, 0}, .hdrColorTarget = images[i], .finalState = std::nullopt});
    }
  }
  if (sharedTemporalPrevious) {
    bindings.push_back({.resource = compileResult.value().resourceAt(sharedTemporalPreviousIndex),
                        .hdrColorTarget = temporal->previous, .incomingState = rhi::ResourceState::ShaderRead,
                        .finalState = std::nullopt});
  }
  if (activeProbeWorldGi != nullptr) {
    const auto& pw = *activeProbeWorldGi;
    if (pw.readOnlyDebugFreeze) {
      std::size_t idx = deferredGiResourceBase;
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = pw.currProbeIncoming,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = &pw.currProbeBuffer});
      const auto& sf = pw.surfel;
      const bool frozenSurfel =
          pw.useSurfaceCache && sf.maintainPipeline != nullptr && sf.tileIndexBuffer != nullptr &&
          sf.poolBuffer != nullptr && sf.tilesX > 0U && sf.tilesY > 0U;
      if (frozenSurfel) {
        bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                            .incomingState = sf.tileIndexIncoming,
                            .finalState = rhi::ResourceState::ComputeShaderRead,
                            .buffer = sf.tileIndexBuffer});
        bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                            .incomingState = sf.poolIncoming,
                            .finalState = rhi::ResourceState::ComputeShaderRead,
                            .buffer = sf.poolBuffer});
      }
    } else {
    const auto& nu = pw.nearUpload;
    const bool runNearUpload = pw.useSurfaceCache && nu.stagingBuffer != nullptr &&
                               (nu.bomSizeBytes > 0U || nu.colOffsetsSizeBytes > 0U || nu.surfaceStaticSizeBytes > 0U ||
                                nu.probesSizeBytes > 0U || (nu.clearSurfaceLit && nu.clearSurfaceLitSizeBytes > 0U));
    const bool nuBom = runNearUpload && nu.bomSizeBytes > 0U;
    const bool nuCol = runNearUpload && nu.colOffsetsSizeBytes > 0U;
    const bool nuStat = runNearUpload && nu.surfaceStaticSizeBytes > 0U;
    const bool nuLit = runNearUpload && nu.clearSurfaceLit && nu.clearSurfaceLitSizeBytes > 0U;
    const bool nuCurrProbe = runNearUpload && nu.probesSizeBytes > 0U;
    const bool nuPrevProbe = nuCurrProbe && nu.writeBothProbeBuffers;
    const bool runLight = pw.useSurfaceCache && pw.lightSurfacesPipeline != nullptr && pw.surfaceLitBuffer != nullptr &&
                          pw.surfaceStaticBuffer != nullptr && pw.surfaceRecordCount > 0U;
    std::size_t idx = deferredGiResourceBase;
    if ((pw.romaRotatePipeline != nullptr && pw.rotatePush.axisMask != 0U) || nuBom) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = pw.bomIncoming,
                          .finalState = nuBom ? std::optional{rhi::ResourceState::ComputeShaderRead} : std::nullopt,
                          .buffer = &pw.bomBuffer});
    }
    if (nuCol) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderRead,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = pw.columnOffsetsBuffer});
    }
    if (nuStat) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderRead,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = pw.surfaceStaticBuffer});
    }
    if (nuLit) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = pw.surfaceLitIncoming,
                          .finalState = runLight ? std::nullopt : std::optional{rhi::ResourceState::ComputeShaderRead},
                          .buffer = pw.surfaceLitBuffer});
    }
    if (nuCurrProbe) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = pw.currProbeIncoming,
                          .finalState = std::nullopt,
                          .buffer = &pw.currProbeBuffer});
    }
    bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                        .incomingState = pw.romaIncoming,
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = &pw.romaBuffer});
    bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                        .incomingState = pw.prevProbeIncoming,
                        .finalState = nuPrevProbe ? std::optional{rhi::ResourceState::ComputeShaderRead} : std::nullopt,
                        .buffer = &pw.prevProbeBuffer});
    bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                        .incomingState = nuCurrProbe ? rhi::ResourceState::ComputeShaderRead : pw.currProbeIncoming,
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = &pw.currProbeBuffer});
    if (runLight) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = nuLit ? rhi::ResourceState::ComputeShaderRead : pw.surfaceLitIncoming,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = pw.surfaceLitBuffer});
    }
    if (pw.screenProbeUpdatePipeline != nullptr && pw.screenParamsBuffer != nullptr &&
        pw.prevScreenProbeBuffer != nullptr && pw.currScreenProbeBuffer != nullptr &&
        pw.screenTilesX > 0U && pw.screenTilesY > 0U) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = pw.prevScreenIncoming,
                          .finalState = std::nullopt,
                          .buffer = pw.prevScreenProbeBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = pw.currScreenIncoming,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = pw.currScreenProbeBuffer});
      if (pw.screenProbeFilterPipeline != nullptr && pw.filteredScreenProbeBuffer != nullptr) {
        bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                            .incomingState = pw.filteredScreenIncoming,
                            .finalState = rhi::ResourceState::ComputeShaderRead,
                            .buffer = pw.filteredScreenProbeBuffer});
      }
    }
    const auto& far = pw.farCascade;
    const bool runFar = pw.useSurfaceCache && far.probeSlotCount > 0U && far.bomBuffer != nullptr &&
                        far.axisBuffer != nullptr && far.romaBuffer != nullptr &&
                        far.columnOffsetsBuffer != nullptr && far.surfaceStaticBuffer != nullptr &&
                        far.surfaceLitBuffer != nullptr && far.paramsBuffer != nullptr;
    if (runFar && far.romaRotatePipeline != nullptr && far.rotatePush.axisMask != 0U) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = far.bomIncoming,
                          .finalState = std::nullopt,
                          .buffer = far.bomBuffer});
    }
    if (runFar) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = far.romaIncoming,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = far.romaBuffer});
      if (pw.lightSurfacesPipeline != nullptr && far.surfaceRecordCount > 0U) {
        bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                            .incomingState = far.surfaceLitIncoming,
                            .finalState = rhi::ResourceState::ComputeShaderRead,
                            .buffer = far.surfaceLitBuffer});
      }
    }
    const bool hasScreen = pw.screenProbeUpdatePipeline != nullptr && pw.screenParamsBuffer != nullptr &&
                           pw.prevScreenProbeBuffer != nullptr && pw.currScreenProbeBuffer != nullptr &&
                           pw.screenTilesX > 0U && pw.screenTilesY > 0U;
    const auto& sf = pw.surfel;
    const bool runSurfel = !hasScreen && pw.useSurfaceCache && sf.tileDepthPipeline != nullptr &&
                           sf.maintainPipeline != nullptr && sf.tilePrefixPipeline != nullptr &&
                           sf.binScatterPipeline != nullptr && sf.spawnPipeline != nullptr &&
                           sf.lightPipeline != nullptr && sf.spatialFilterPipeline != nullptr &&
                           sf.paramsBuffer != nullptr && sf.poolBuffer != nullptr && sf.metaBuffer != nullptr &&
                           sf.tileIndexBuffer != nullptr && sf.tileScratchBuffer != nullptr &&
                           sf.rawIrrBuffer != nullptr && sf.tilesX > 0U && sf.tilesY > 0U;
    if (runSurfel) {
      // 17 SSA aliases across 5 physical DeviceLocal buffers; only the final alias of each sets finalState.
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = sf.metaIncoming,
                          .finalState = std::nullopt,
                          .buffer = sf.metaBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = sf.tileScratchIncoming,
                          .finalState = std::nullopt,
                          .buffer = sf.tileScratchBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = sf.poolIncoming,
                          .finalState = std::nullopt,
                          .buffer = sf.poolBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = std::nullopt,
                          .buffer = sf.metaBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = std::nullopt,
                          .buffer = sf.tileScratchBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = std::nullopt,
                          .buffer = sf.metaBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = std::nullopt,
                          .buffer = sf.tileScratchBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = sf.tileIndexIncoming,
                          .finalState = std::nullopt,
                          .buffer = sf.tileIndexBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = sf.tileScratchBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = sf.tileIndexBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = std::nullopt,
                          .buffer = sf.poolBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = std::nullopt,
                          .buffer = sf.metaBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = sf.rawIrrIncoming,
                          .finalState = std::nullopt,
                          .buffer = sf.rawIrrBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = std::nullopt,
                          .buffer = sf.poolBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = sf.metaBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = sf.rawIrrBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderWrite,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = sf.poolBuffer});
    }
    }
  } else if (opaqueProbe && opaqueProbe->diffuseGi) {
    const auto& gi = *opaqueProbe->diffuseGi;
    bindings.push_back({.resource = compileResult.value().resourceAt(deferredGiResourceBase),
                        .hdrColorTarget = &gi.trace, .incomingState = gi.traceIncoming,
                        .finalState = rhi::ResourceState::ShaderRead});
    bindings.push_back({.resource = compileResult.value().resourceAt(deferredGiResourceBase + 1),
                        .hdrColorTarget = &gi.composition, .finalState = std::nullopt});
    if (gi.previousTrace) {
      bindings.push_back({.resource = compileResult.value().resourceAt(deferredGiResourceBase + 2),
                          .hdrColorTarget = gi.previousTrace, .incomingState = rhi::ResourceState::ShaderRead,
                          .finalState = std::nullopt});
    }
  }
  if (opaqueProbe && opaqueProbe->specularGi) {
    const auto& sg = *opaqueProbe->specularGi;
    const bool twoPassFilter = sg.twoPassFilter && (sg.prevSpecBuffer != nullptr && sg.prevVarianceBuffer != nullptr);
    std::size_t idx = specularGiResourceBase;
    if (sg.prevSpecBuffer != nullptr) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = sg.prevSpecIncoming,
                          .finalState = std::nullopt,
                          .buffer = sg.prevSpecBuffer});
    }
    bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                        .incomingState = sg.currSpecIncoming,
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = &sg.currSpecBuffer});
    if (sg.prevVarianceBuffer != nullptr) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = sg.prevVarianceIncoming,
                          .finalState = std::nullopt,
                          .buffer = sg.prevVarianceBuffer});
    }
    bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                        .incomingState = sg.currVarianceIncoming,
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = &sg.currVarianceBuffer});
    if (twoPassFilter) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderRead,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = sg.prevSpecBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = rhi::ResourceState::ComputeShaderRead,
                          .finalState = rhi::ResourceState::ComputeShaderRead,
                          .buffer = sg.prevVarianceBuffer});
    }
    bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                        .incomingState = sg.filteredSpecIncoming,
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = &sg.filteredSpecBuffer});
    bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                        .hdrColorTarget = &sg.composition,
                        .finalState = std::nullopt});
  }
  if (projectedDecals) {
    bindings.push_back({.resource = compileResult.value().resourceAt(decalResourceIndex),
                        .hdrColorTarget = &projectedDecals->hdrTarget,
                        .finalState = std::nullopt});
  }
  if (waterSurfaces) {
    bindings.push_back({.resource = compileResult.value().resourceAt(waterResourceIndex),
                        .hdrColorTarget = &waterSurfaces->hdrTarget,
                        .finalState = std::nullopt});
  }
  if (volumetricFog != nullptr) {
    const auto& vf = *volumetricFog;
    std::size_t idx = volFogResourceBase;
    if (volFogHasPrevRes) {
      bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                          .incomingState = vf.prevIncoming,
                          .finalState = std::nullopt,
                          .buffer = &vf.prevScatteringBuffer});
    }
    bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                        .incomingState = vf.currIncoming,
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = &vf.currScatteringBuffer});
    bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                        .incomingState = vf.integratedIncoming,
                        .finalState = rhi::ResourceState::FragmentStorageRead,
                        .buffer = &vf.integratedBuffer});
    bindings.push_back({.resource = compileResult.value().resourceAt(idx++),
                        .hdrColorTarget = const_cast<rhi::HdrColorTarget*>(volFogInputColor),
                        .finalState = std::nullopt,
                        .load = volFogInPlacePooled ? rhi::AttachmentLoad::Clear : rhi::AttachmentLoad::Load});
  }
  if (temporal) {
    bindings.push_back({.resource = compileResult.value().resourceAt(temporalResourceBase),
                        .hdrColorTarget = &temporal->next, .incomingState = temporal->nextIncoming,
                        .finalState = rhi::ResourceState::ShaderRead});
  }
  if (depthOfField)
    bindings.push_back({.resource = compileResult.value().resourceAt(depthOfFieldResource),
                        .hdrColorTarget = &depthOfField->color, .finalState = std::nullopt});
  if (blendTarget)
    bindings.push_back({.resource = compileResult.value().resourceAt(blendResource),
                        .hdrColorTarget = blendTarget, .finalState = std::nullopt});
  if (runSoftVfx) {
    bindings.push_back({.resource = compileResult.value().resourceAt(vfxSoftResource),
                        .hdrColorTarget = vfxParticles->softHdrTarget,
                        .finalState = std::nullopt});
  }
  if (runGpuVfx) {
    bindings.push_back({.resource = compileResult.value().resourceAt(vfxGpuResourceBase),
                        .incomingState = migrateGpuState ? rhi::ResourceState::TransferDestination
                                                         : vfxParticles->gpuStateIncoming,
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = vfxParticles->gpuStateBuffer});
    bindings.push_back({.resource = compileResult.value().resourceAt(vfxGpuResourceBase + 1U),
                        .incomingState = rhi::ResourceState::Undefined,
                        .finalState = std::nullopt,
                        .buffer = vfxParticles->gpuInstanceBuffer});
    bindings.push_back({.resource = compileResult.value().resourceAt(vfxGpuResourceBase + 2U),
                        .hdrColorTarget = vfxParticles->gpuHdrTarget,
                        .finalState = std::nullopt});
    bindings.push_back({.resource = compileResult.value().resourceAt(vfxGpuResourceBase + 3U),
                        .incomingState = rhi::ResourceState::Undefined,
                        .finalState = std::nullopt,
                        .buffer = vfxParticles->gpuIndirectBuffer});
    bindings.push_back({.resource = compileResult.value().resourceAt(vfxGpuResourceBase + 4U),
                        .incomingState = rhi::ResourceState::TransferDestination,
                        .finalState = std::nullopt,
                        .buffer = vfxParticles->gpuIndirectBuffer});
    if (migrateGpuState) {
      bindings.push_back({.resource = compileResult.value().resourceAt(vfxGpuResourceBase + 5U),
                          .incomingState = vfxParticles->gpuPrevStateIncoming,
                          .finalState = std::nullopt,
                          .buffer = vfxParticles->gpuPrevStateBuffer});
      bindings.push_back({.resource = compileResult.value().resourceAt(vfxGpuResourceBase + 6U),
                          .incomingState = rhi::ResourceState::Undefined,
                          .finalState = std::nullopt,
                          .buffer = vfxParticles->gpuStateBuffer});
    }
  }
  // Plan 0044 M2: bloom resource bindings (each is an HdrColorTarget; no
  // clear -- bloom passes write over every pixel of their small targets).
  // Plan 0044 M2: bloom resource bindings by declaration index -- the four
  // fixed resources are always 0..3; bloom's D1..D6, U1..U5 and composite
  // follow at 4..15 when bloomOn. Each is an HdrColorTarget; no clear
  // value -- every bloom pass writes every pixel of its small target.
  if (bloomOn) {
    for (std::size_t i = 0; i < kBloomLevelCount; ++i) {
      bindings.push_back({.resource = compileResult.value().resourceAt(bloomResourceBase + i),
                          .hdrColorTarget = &bloom->targets.downsampleTarget(i),
                          .finalState = std::nullopt});
    }
    for (std::size_t i = 0; i < kBloomLevelCount - 1; ++i) {
      bindings.push_back({.resource = compileResult.value().resourceAt(bloomResourceBase + kBloomLevelCount + i),
                          .hdrColorTarget = &bloom->targets.upsampleTarget(i),
                          .finalState = std::nullopt});
    }
    bindings.push_back({.resource = compileResult.value().resourceAt(bloomResourceBase + 2 * kBloomLevelCount - 1),
                        .hdrColorTarget = bloom->targets.hasCompositeTarget() ? &bloom->targets.compositeTarget()
                                                                              : &hdrColorTarget,
                        .finalState = std::nullopt});
  }
  if (lookLut) {
    const auto& graph = compileResult.value();
    bindings.push_back({.resource = graph.resourceAt(graph.resourceCount() - 1),
                        .sampledTexture = &lookLut->texture, .incomingState = rhi::ResourceState::ShaderRead,
                        .finalState = std::nullopt});
  }
  // Apply RenderGraph transient HDR pool physical bindings and in-place AttachmentLoad::Load flags.
  if (!resolvedHdrTargets.empty()) {
    for (auto& binding : bindings) {
      const std::size_t idx = binding.resource.index();
      if (idx < resolvedHdrTargets.size() && resolvedHdrTargets[idx] != nullptr) {
        binding.hdrColorTarget = resolvedHdrTargets[idx];
        if (inPlaceLoadResources.count(idx) != 0U) binding.load = rhi::AttachmentLoad::Load;
      }
    }
  }
  // Plan 0066 P3 (ADR-0133 D3): bindings 2 and 1 are the colour target and
  // the depth Texture.
  const std::vector<atlantis::rhi::ResourceState> endStates =
      atlantis::render_graph::execute(compileResult.value(), bindings, commandList);
  atlantis::rhi::HdrColorTarget* finalHdrPtr =
      (outputHdrIdx < resolvedHdrTargets.size() && resolvedHdrTargets[outputHdrIdx] != nullptr)
          ? resolvedHdrTargets[outputHdrIdx]
          : const_cast<atlantis::rhi::HdrColorTarget*>(outputHdrFallback);
  return FrameEndStates{.color = endStates[2], .depth = endStates[1], .stats = drawStats, .finalHdrColor = finalHdrPtr};
}

FrameEndStates Renderer::drawFrame(atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& colorTarget,
                          atlantis::rhi::Texture& depthTarget, atlantis::rhi::Buffer& cameraUniformBuffer,
                          std::span<const DrawItem> drawItems, atlantis::rhi::ResourceState finalColorState,
                          atlantis::rhi::HdrColorTarget& hdrColorTarget,
                          atlantis::rhi::Buffer& fullscreenTriangleVertexBuffer,
                          atlantis::rhi::Buffer& fullscreenTriangleIndexBuffer,
                          atlantis::rhi::Pipeline& outputTransformPipeline,
                          atlantis::rhi::Sampler& outputTransformSampler,
                          float outputTransformExposureCompensationEv,
                          const EnvironmentLighting* environmentLighting, atlantis::rhi::Pipeline* skyPipeline,
                          atlantis::rhi::ShadowMap& shadowMap, atlantis::rhi::Sampler& shadowMapSampler,
                          atlantis::rhi::Pipeline& shadowCastPipeline, atlantis::rhi::Buffer& shadowLightSpaceBuffer,
                          std::span<const DrawItem> shadowCasterDrawItems,
                          const std::optional<std::array<float, 3>>& cameraWorldPosition,
                          const BloomInput* bloom, const LocalShadowInput* localShadow,
                          const PlanarReflectionInput* planar, const ShadowGradeOutput* shadowGrade,
                          const AmbientOcclusionInput* ambientOcclusion,
                          const TemporalAntialiasingInput* temporal,
                          const ScreenSpaceDiffuseGiInput* diffuseGi, const LookLutOutput* lookLut,
                          const DepthOfFieldInput* depthOfField, const DeferredFrameInput* deferred,
                          bool blackSkyBackground) {
  return drawFrame(commandList, FrameRenderParams{
      .colorTarget = colorTarget,
      .depthTarget = depthTarget,
      .cameraUniformBuffer = cameraUniformBuffer,
      .drawItems = drawItems,
      .finalColorState = finalColorState,
      .hdrColorTarget = hdrColorTarget,
      .fullscreenTriangleVertexBuffer = fullscreenTriangleVertexBuffer,
      .fullscreenTriangleIndexBuffer = fullscreenTriangleIndexBuffer,
      .outputTransformPipeline = outputTransformPipeline,
      .outputTransformSampler = outputTransformSampler,
      .outputTransformExposureCompensationEv = outputTransformExposureCompensationEv,
      .environmentLighting = environmentLighting,
      .skyPipeline = skyPipeline,
      .shadowMap = shadowMap,
      .shadowMapSampler = shadowMapSampler,
      .shadowCastPipeline = shadowCastPipeline,
      .shadowLightSpaceBuffer = shadowLightSpaceBuffer,
      .shadowCasterDrawItems = shadowCasterDrawItems,
      .cameraWorldPosition = cameraWorldPosition,
      .bloom = bloom,
      .localShadow = localShadow,
      .planar = planar,
      .shadowGrade = shadowGrade,
      .ambientOcclusion = ambientOcclusion,
      .temporal = temporal,
      .diffuseGi = diffuseGi,
      .lookLut = lookLut,
      .depthOfField = depthOfField,
      .deferred = deferred,
      .blackSkyBackground = blackSkyBackground,
  });
}

bool Renderer::drawBaseColorDiagnostic(rhi::CommandList& commands, rhi::RenderTarget& target,
                                      rhi::Texture& depth, rhi::Buffer& uniforms,
                                      rhi::Pipeline& pipeline, const DrawItem& item) {
  return drawMaterialDiagnostic(commands, target, depth, uniforms, pipeline, item, item.material->sampledTexture());
}

bool Renderer::drawMaterialDiagnostic(rhi::CommandList& commands, rhi::RenderTarget& target,
                                      rhi::Texture& depth, rhi::Buffer& uniforms,
                                      rhi::Pipeline& pipeline, const DrawItem& item,
                                      const rhi::SampledTexture* texture) {
  render_graph::RenderGraphBuilder graph;
  const auto color = graph.declareResource("diagnostic-color");
  const auto depthResource = graph.declareResource("diagnostic-depth");
  const auto pass = graph.declarePass("material-diagnostic");
  graph.writes(pass, color, rhi::ResourceState::ColorAttachmentOutput);
  graph.writes(pass, depthResource, rhi::ResourceState::DepthAttachmentReadWrite);
  graph.setExecute(pass, [&](rhi::CommandList& cmd) {
    cmd.bindPipeline(pipeline);
    cmd.bindVertexBuffer(item.mesh->vertexBuffer());
    cmd.bindIndexBuffer(item.mesh->indexBuffer());
    cmd.bindUniformBuffer(uniforms);
    if (texture) cmd.bindTexture(1, *texture, *item.material->sampler());
    cmd.pushConstant(item.objectToWorld.data(), item.objectToWorld.size() * sizeof(float));
    cmd.drawIndexed(item.mesh->indexCount());
  });
  const auto compiled = graph.compile();
  if (compiled.isErr()) return false;
  const std::vector<render_graph::ResourceBinding> bindings{
      {.resource = compiled.value().resourceAt(0), .target = &target,
       .colorClear = {0, 0, 0, 0}, .finalState = rhi::ResourceState::TransferSource},
      {.resource = compiled.value().resourceAt(1), .depthTexture = &depth,
       .depthClear = 1.0f, .finalState = std::nullopt}};
  render_graph::execute(compiled.value(), bindings, commands);
  return commands.recordingValid();
}

}  // namespace atlantis::renderer

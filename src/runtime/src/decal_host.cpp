#include <atlantis/runtime/decal_host.h>

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/planar_reflection.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <fstream>
#include <numeric>

namespace atlantis::runtime {

namespace {

[[nodiscard]] std::vector<std::uint32_t> loadSpirvWords(const std::string& path) {
  if (path.empty()) return {};
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in) return {};
  const auto bytes = in.tellg();
  if (bytes <= 0 || (bytes % 4) != 0) return {};
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4u);
  in.seekg(0, std::ios::beg);
  if (!in.read(reinterpret_cast<char*>(words.data()), bytes)) return {};
  return words;
}

[[nodiscard]] bool finite2(const std::array<float, 2>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]);
}

[[nodiscard]] bool finite3(const std::array<float, 3>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

[[nodiscard]] bool finite4(const std::array<float, 4>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]) && std::isfinite(v[3]);
}

[[nodiscard]] bool isValidShape(atlantis::renderer::DecalShape shape) noexcept {
  const auto raw = static_cast<std::uint8_t>(shape);
  return raw <= static_cast<std::uint8_t>(atlantis::renderer::DecalShape::DashedStrip);
}

[[nodiscard]] bool isValidBlendMode(atlantis::renderer::DecalBlendMode mode) noexcept {
  return mode == atlantis::renderer::DecalBlendMode::AlphaBlend ||
         mode == atlantis::renderer::DecalBlendMode::Additive;
}

}  // namespace

void DecalHost::setShaderPaths(std::string decalVertexSpirvPath, std::string decalFragmentSpirvPath,
                               std::string copyVertexSpirvPath, std::string copyFragmentSpirvPath) {
  decalVertexSpirvPath_ = std::move(decalVertexSpirvPath);
  decalFragmentSpirvPath_ = std::move(decalFragmentSpirvPath);
  copyVertexSpirvPath_ = std::move(copyVertexSpirvPath);
  copyFragmentSpirvPath_ = std::move(copyFragmentSpirvPath);
  initFailed_ = false;
}

void DecalHost::setDeferredPbrShaderPaths(std::string accumVertexSpirvPath, std::string accumFragmentSpirvPath,
                                          std::string fullscreenVertexSpirvPath,
                                          std::string applySurfaceFragmentSpirvPath,
                                          std::string applyShadingFragmentSpirvPath) {
  pbrAccumVertexSpirvPath_ = std::move(accumVertexSpirvPath);
  pbrAccumFragmentSpirvPath_ = std::move(accumFragmentSpirvPath);
  pbrFullscreenVertexSpirvPath_ = std::move(fullscreenVertexSpirvPath);
  pbrApplySurfaceFragmentSpirvPath_ = std::move(applySurfaceFragmentSpirvPath);
  pbrApplyShadingFragmentSpirvPath_ = std::move(applyShadingFragmentSpirvPath);
  pbrInitFailed_ = false;
}

std::optional<std::uint32_t> DecalHost::registerTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                             std::span<const std::uint8_t> rgbaPixels,
                                                             bool nearestFilter, bool linearColorSpace) {
  if (width == 0u || height == 0u || width > kMaxTextureDim || height > kMaxTextureDim) return std::nullopt;
  const std::size_t expectedBytes = static_cast<std::size_t>(width) * static_cast<std::size_t>(height) * 4u;
  if (rgbaPixels.size() != expectedBytes) return std::nullopt;

  for (std::uint32_t i = 0; i < kMaxTextures; ++i) {
    TextureSlot& slot = textureSlots_[i];
    if (slot.occupied) continue;
    slot.occupied = true;
    slot.nearestFilter = nearestFilter;
    slot.linearColorSpace = linearColorSpace;
    slot.width = width;
    slot.height = height;
    slot.pendingPixels.assign(rgbaPixels.begin(), rgbaPixels.end());
    slot.gpuTexture.reset();
    return encodeHandle(i + 1u, slot.generation);
  }
  return std::nullopt;
}

bool DecalHost::releaseTexture(std::uint32_t handle, atlantis::rhi::Device* device) {
  if (handle == 0u || !isValidTextureHandle(handle)) return false;
  const std::uint32_t idx = handleIndex(handle) - 1u;
  TextureSlot& slot = textureSlots_[idx];
  if (slot.gpuTexture) {
    if (device != nullptr) {
      static_cast<void>(device->waitIdle());
      slot.gpuTexture.reset();
    } else {
      retiredTextures_.push_back(std::move(slot.gpuTexture));
    }
  }
  slot.pendingPixels.clear();
  slot.occupied = false;
  slot.width = 0u;
  slot.height = 0u;
  slot.generation = (slot.generation + 1u) & 0xFFFu;
  if (slot.generation == 0u) slot.generation = 1u;
  return true;
}

bool DecalHost::isValidTextureHandle(std::uint32_t handle) const noexcept {
  if (handle == 0u) return true;
  const std::uint32_t rawIdx = handleIndex(handle);
  if (rawIdx == 0u || rawIdx > kMaxTextures) return false;
  const TextureSlot& slot = textureSlots_[rawIdx - 1u];
  return slot.occupied && slot.generation == handleGeneration(handle);
}

std::uint32_t DecalHost::liveTextureCount() const noexcept {
  std::uint32_t count = 0u;
  for (const TextureSlot& slot : textureSlots_) {
    if (slot.occupied) ++count;
  }
  return count;
}

bool DecalHost::setDecals(std::span<const ProjectedDecalCommand> commands) {
  if (commands.empty()) {
    clearDecals();
    return true;
  }
  if (commands.size() > kMaxDecals) return false;

  for (const ProjectedDecalCommand& c : commands) {
    if (!finite3(c.position) || !finite3(c.eulerRadians) || !finite3(c.halfExtents) || !finite4(c.color) ||
        !finite3(c.shapeParams) || !std::isfinite(c.normalFadeMin) || !std::isfinite(c.verticalFade) ||
        !finite2(c.uvScale)) {
      return false;
    }
    if (c.halfExtents[0] <= 0.0f || c.halfExtents[1] <= 0.0f || c.halfExtents[2] <= 0.0f) return false;
    if (c.color[3] < 0.0f || c.color[3] > 1.0f) return false;
    if (!isValidShape(c.shape) || !isValidBlendMode(c.blendMode)) return false;
    if (!isValidTextureHandle(c.textureHandle)) return false;
  }

  commands_.assign(commands.begin(), commands.end());
  return true;
}

void DecalHost::clearDecals() noexcept {
  commands_.clear();
  scratchBatches_.clear();
}

bool DecalHost::setPbrDecals(std::span<const DeferredPbrDecalCommand> commands) {
  if (commands.empty()) {
    clearPbrDecals();
    return true;
  }
  if (commands.size() > kMaxDecals) return false;
  constexpr std::uint32_t kAllReceivers =
      atlantis::renderer::kDecalReceiverTerrain | atlantis::renderer::kDecalReceiverGeometry |
      atlantis::renderer::kDecalReceiverFoliage;

  for (const DeferredPbrDecalCommand& c : commands) {
    if (!finite3(c.position) || !finite3(c.eulerRadians) || !finite3(c.halfExtents) || !finite4(c.baseColor) ||
        !finite3(c.shapeParams) || !std::isfinite(c.normalFadeMin) || !std::isfinite(c.verticalFade) ||
        !finite2(c.uvScale) || !std::isfinite(c.roughness) || !std::isfinite(c.metallic) ||
        !std::isfinite(c.aoStrength) || !std::isfinite(c.normalStrength) || !std::isfinite(c.albedoWeight) ||
        !std::isfinite(c.normalWeight) || !std::isfinite(c.pbrWeight)) {
      return false;
    }
    if (c.halfExtents[0] <= 0.0f || c.halfExtents[1] <= 0.0f || c.halfExtents[2] <= 0.0f) return false;
    if (c.baseColor[0] < 0.0f || c.baseColor[1] < 0.0f || c.baseColor[2] < 0.0f || c.baseColor[3] < 0.0f ||
        c.baseColor[3] > 1.0f) {
      return false;
    }
    if (c.roughness < 0.04f || c.roughness > 1.0f || c.metallic < 0.0f || c.metallic > 1.0f ||
        c.aoStrength < 0.0f || c.aoStrength > 1.0f || c.normalStrength < 0.0f || c.normalStrength > 2.0f ||
        c.albedoWeight < 0.0f || c.albedoWeight > 1.0f || c.normalWeight < 0.0f || c.normalWeight > 1.0f ||
        c.pbrWeight < 0.0f || c.pbrWeight > 1.0f) {
      return false;
    }
    if (!isValidShape(c.shape) || c.receiverMask == 0u || (c.receiverMask & ~kAllReceivers) != 0u) return false;
    if (!isValidTextureHandle(c.albedoTextureHandle) || !isValidTextureHandle(c.normalTextureHandle) ||
        !isValidTextureHandle(c.armTextureHandle)) {
      return false;
    }
  }

  pbrCommands_.assign(commands.begin(), commands.end());
  return true;
}

void DecalHost::clearPbrDecals() noexcept {
  pbrCommands_.clear();
  scratchPbrBatches_.clear();
}

void DecalHost::composeObbTransforms(const std::array<float, 3>& position, const std::array<float, 3>& eulerRadians,
                                     const std::array<float, 3>& halfExtents, std::array<float, 16>& outDecalToWorld,
                                     std::array<float, 16>& outWorldToDecal) noexcept {
  // Exact match to world::Transform (ADR-0050): R = Ry(yaw) * Rx(pitch) * Rz(roll), M = T * R * S.
  const float cx = std::cos(eulerRadians[0]);
  const float sx = std::sin(eulerRadians[0]);
  const float cy = std::cos(eulerRadians[1]);
  const float sy = std::sin(eulerRadians[1]);
  const float cz = std::cos(eulerRadians[2]);
  const float sz = std::sin(eulerRadians[2]);

  // Orthonormal rotation columns r0, r1, r2.
  const float r00 = cy * cz + sy * sx * sz;
  const float r10 = cx * sz;
  const float r20 = -sy * cz + cy * sx * sz;

  const float r01 = -cy * sz + sy * sx * cz;
  const float r11 = cx * cz;
  const float r21 = sy * sz + cy * sx * cz;

  const float r02 = sy * cx;
  const float r12 = -sx;
  const float r22 = cy * cx;

  // Full box extents map unit cube [-0.5, +0.5]^3 to [-halfExtents, +halfExtents].
  const float fx = halfExtents[0] * 2.0f;
  const float fy = halfExtents[1] * 2.0f;
  const float fz = halfExtents[2] * 2.0f;

  outDecalToWorld = {
      r00 * fx, r10 * fx, r20 * fx, 0.0f,
      r01 * fy, r11 * fy, r21 * fy, 0.0f,
      r02 * fz, r12 * fz, r22 * fz, 0.0f,
      position[0], position[1], position[2], 1.0f,
  };

  // Analytical inverse M^-1 = S^-1 * R^T * T^-1 (exact since R is orthonormal and fx,fy,fz > 0).
  const float invFx = 1.0f / fx;
  const float invFy = 1.0f / fy;
  const float invFz = 1.0f / fz;

  const float tx = -(r00 * position[0] + r10 * position[1] + r20 * position[2]) * invFx;
  const float ty = -(r01 * position[0] + r11 * position[1] + r21 * position[2]) * invFy;
  const float tz = -(r02 * position[0] + r12 * position[1] + r22 * position[2]) * invFz;

  outWorldToDecal = {
      r00 * invFx, r01 * invFy, r02 * invFz, 0.0f,
      r10 * invFx, r11 * invFy, r12 * invFz, 0.0f,
      r20 * invFx, r21 * invFy, r22 * invFz, 0.0f,
      tx, ty, tz, 1.0f,
  };
}

PreparedDecalCpuData DecalHost::buildPreparedBatches(
    const std::optional<std::array<float, 16>>& primaryFrustumClip) const {
  PreparedDecalCpuData result;
  if (commands_.empty()) return result;

  struct SurvivingEntry {
    std::size_t sourceIndex = 0;
    std::int32_t sortOrder = 0;
    atlantis::renderer::DecalBlendMode blendMode = atlantis::renderer::DecalBlendMode::AlphaBlend;
    std::uint32_t textureHandle = 0;
    atlantis::renderer::DecalGpuRecord record{};
  };

  std::vector<SurvivingEntry> survivors;
  survivors.reserve(commands_.size());

  constexpr std::array<float, 3> kUnitMin{-0.5f, -0.5f, -0.5f};
  constexpr std::array<float, 3> kUnitMax{+0.5f, +0.5f, +0.5f};

  for (std::size_t i = 0; i < commands_.size(); ++i) {
    const ProjectedDecalCommand& c = commands_[i];
    if (c.color[3] <= 0.0f) continue;

    atlantis::renderer::DecalGpuRecord rec{};
    composeObbTransforms(c.position, c.eulerRadians, c.halfExtents, rec.decalToWorld, rec.worldToDecal);
    if (primaryFrustumClip.has_value() &&
        !atlantis::renderer::overlapsPlanarFrustum(*primaryFrustumClip, rec.decalToWorld, kUnitMin, kUnitMax)) {
      continue;
    }

    rec.color = c.color;
    rec.shapeParams = {static_cast<float>(static_cast<std::uint8_t>(c.shape)), c.shapeParams[0], c.shapeParams[1],
                       c.shapeParams[2]};
    rec.fadeAndUv = {c.normalFadeMin, c.verticalFade, c.uvScale[0], c.uvScale[1]};

    // Normalize released/stale handle safely to 0 (default white texture) so GPU binding stays valid.
    const std::uint32_t resolvedHandle = isValidTextureHandle(c.textureHandle) ? c.textureHandle : 0u;
    survivors.push_back(SurvivingEntry{
        .sourceIndex = i,
        .sortOrder = c.sortOrder,
        .blendMode = c.blendMode,
        .textureHandle = resolvedHandle,
        .record = rec,
    });
  }

  if (survivors.empty()) return result;

  std::stable_sort(survivors.begin(), survivors.end(), [](const SurvivingEntry& a, const SurvivingEntry& b) {
    if (a.sortOrder != b.sortOrder) return a.sortOrder < b.sortOrder;
    if (a.blendMode != b.blendMode) return static_cast<std::uint8_t>(a.blendMode) < static_cast<std::uint8_t>(b.blendMode);
    return a.textureHandle < b.textureHandle;
  });

  result.records.reserve(survivors.size());
  for (std::size_t i = 0; i < survivors.size(); ++i) {
    const SurvivingEntry& e = survivors[i];
    result.records.push_back(e.record);
    if (result.batches.empty() || result.batches.back().blendMode != e.blendMode ||
        result.batches.back().textureHandle != e.textureHandle) {
      result.batches.push_back(PreparedDecalBatchPlan{
          .firstInstance = static_cast<std::uint32_t>(i),
          .instanceCount = 1u,
          .blendMode = e.blendMode,
          .textureHandle = e.textureHandle,
      });
    } else {
      ++result.batches.back().instanceCount;
    }
  }
  return result;
}

PreparedPbrDecalCpuData DecalHost::buildPreparedPbrBatches(
    const std::optional<std::array<float, 16>>& primaryFrustumClip) const {
  PreparedPbrDecalCpuData result;
  if (pbrCommands_.empty()) return result;

  struct SurvivingPbr {
    std::int32_t sortOrder = 0;
    std::uint32_t albedoHandle = 0;
    std::uint32_t normalHandle = 0;
    std::uint32_t armHandle = 0;
    atlantis::renderer::PbrDecalGpuRecord record{};
  };

  std::vector<SurvivingPbr> survivors;
  survivors.reserve(pbrCommands_.size());
  constexpr std::array<float, 3> kUnitMin{-0.5f, -0.5f, -0.5f};
  constexpr std::array<float, 3> kUnitMax{+0.5f, +0.5f, +0.5f};

  for (const DeferredPbrDecalCommand& c : pbrCommands_) {
    if (c.baseColor[3] <= 0.0f) continue;
    if (c.albedoWeight <= 0.0f && c.normalWeight <= 0.0f && c.pbrWeight <= 0.0f) continue;

    atlantis::renderer::PbrDecalGpuRecord rec{};
    composeObbTransforms(c.position, c.eulerRadians, c.halfExtents, rec.decalToWorld, rec.worldToDecal);
    if (primaryFrustumClip.has_value() &&
        !atlantis::renderer::overlapsPlanarFrustum(*primaryFrustumClip, rec.decalToWorld, kUnitMin, kUnitMax)) {
      continue;
    }

    rec.baseColor = c.baseColor;
    rec.shapeParams = {static_cast<float>(static_cast<std::uint8_t>(c.shape)), c.shapeParams[0], c.shapeParams[1],
                       c.shapeParams[2]};
    rec.fadeAndUv = {c.normalFadeMin, c.verticalFade, c.uvScale[0], c.uvScale[1]};
    rec.pbrFactors = {c.roughness, c.metallic, c.aoStrength, c.normalStrength};
    rec.albedoWeight = c.albedoWeight;
    rec.normalWeight = c.normalWeight;
    rec.pbrWeight = c.pbrWeight;
    rec.receiverMask = c.receiverMask;

    survivors.push_back(SurvivingPbr{
        .sortOrder = c.sortOrder,
        .albedoHandle = isValidTextureHandle(c.albedoTextureHandle) ? c.albedoTextureHandle : 0u,
        .normalHandle = isValidTextureHandle(c.normalTextureHandle) ? c.normalTextureHandle : 0u,
        .armHandle = isValidTextureHandle(c.armTextureHandle) ? c.armTextureHandle : 0u,
        .record = rec,
    });
  }

  if (survivors.empty()) return result;

  std::stable_sort(survivors.begin(), survivors.end(), [](const SurvivingPbr& a, const SurvivingPbr& b) {
    if (a.sortOrder != b.sortOrder) return a.sortOrder < b.sortOrder;
    if (a.albedoHandle != b.albedoHandle) return a.albedoHandle < b.albedoHandle;
    if (a.normalHandle != b.normalHandle) return a.normalHandle < b.normalHandle;
    return a.armHandle < b.armHandle;
  });

  result.records.reserve(survivors.size());
  for (std::size_t i = 0; i < survivors.size(); ++i) {
    const SurvivingPbr& e = survivors[i];
    result.records.push_back(e.record);
    if (result.batches.empty() || result.batches.back().albedoTextureHandle != e.albedoHandle ||
        result.batches.back().normalTextureHandle != e.normalHandle ||
        result.batches.back().armTextureHandle != e.armHandle) {
      result.batches.push_back(PreparedPbrDecalBatchPlan{
          .firstInstance = static_cast<std::uint32_t>(i),
          .instanceCount = 1u,
          .albedoTextureHandle = e.albedoHandle,
          .normalTextureHandle = e.normalHandle,
          .armTextureHandle = e.armHandle,
      });
    } else {
      ++result.batches.back().instanceCount;
    }
  }
  return result;
}

bool DecalHost::uploadPendingTexture(atlantis::rhi::Device& device, TextureSlot& slot, const char* debugName) {
  (void)debugName;
  if (slot.pendingPixels.empty()) return slot.gpuTexture != nullptr;
  auto tex = device.createSampledTexture({
      .extent = {slot.width, slot.height},
      .format = slot.linearColorSpace ? atlantis::rhi::SampledTextureFormat::Rgba8Unorm
                                      : atlantis::rhi::SampledTextureFormat::Rgba8Srgb,
      .debugName = ATL_DEBUG_NAME(debugName),
  });
  auto staging = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Staging,
      .sizeBytes = slot.pendingPixels.size(),
      .debugName = ATL_DEBUG_NAME("decal_tex_staging"),
  });
  auto submitTarget = device.createOffscreenTarget({
      .extent = {1u, 1u},
      .debugName = ATL_DEBUG_NAME("decal_upload_target"),
  });
  auto cmdList = device.createCommandList();
  if (tex.isErr() || staging.isErr() || submitTarget.isErr() || cmdList.isErr()) return false;

  std::memcpy(staging.value()->mappedData(), slot.pendingPixels.data(), slot.pendingPixels.size());
  auto borrowedTarget = submitTarget.value()->acquireTarget();
  if (borrowedTarget.isErr()) return false;

  atlantis::render_graph::RenderGraphBuilder builder;
  const auto res = builder.declareResource("decal-tex-upload");
  const auto pass = builder.declarePass("decal-tex-upload");
  builder.writes(pass, res, atlantis::rhi::ResourceState::TransferDestination);
  atlantis::rhi::Buffer& stagingRef = *staging.value();
  atlantis::rhi::SampledTexture& destRef = *tex.value();
  builder.setExecute(pass, [&stagingRef, &destRef](atlantis::rhi::CommandList& cmd) {
    cmd.copyBufferToTexture(stagingRef, destRef);
  });
  auto compiled = builder.compile();
  if (compiled.isErr()) return false;
  atlantis::render_graph::execute(compiled.value(),
                                  {{.resource = compiled.value().resourceAt(0),
                                    .sampledTexture = &destRef,
                                    .finalState = atlantis::rhi::ResourceState::ShaderRead}},
                                  *cmdList.value());
  if (device.submit(std::move(cmdList.value()), *borrowedTarget.value()).isErr() || device.waitIdle().isErr()) {
    return false;
  }

  slot.gpuTexture = std::move(tex.value());
  slot.pendingPixels.clear();
  return true;
}

bool DecalHost::ensureSharedGpuResources(atlantis::rhi::Device& device) {
  if (whiteTexture_) return true;

  auto lin = device.createSampler({
      .filter = atlantis::rhi::Filter::Linear,
      .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
      .debugName = ATL_DEBUG_NAME("decal_linear_sampler"),
  });
  auto near = device.createSampler({
      .filter = atlantis::rhi::Filter::Nearest,
      .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
      .debugName = ATL_DEBUG_NAME("decal_nearest_sampler"),
  });
  if (lin.isErr() || near.isErr()) return false;

  TextureSlot whiteSlot;
  whiteSlot.width = 1u;
  whiteSlot.height = 1u;
  whiteSlot.pendingPixels = {255u, 255u, 255u, 255u};
  TextureSlot flatNormalSlot;
  flatNormalSlot.width = 1u;
  flatNormalSlot.height = 1u;
  flatNormalSlot.linearColorSpace = true;
  flatNormalSlot.pendingPixels = {128u, 128u, 255u, 255u};
  TextureSlot linearWhiteSlot;
  linearWhiteSlot.width = 1u;
  linearWhiteSlot.height = 1u;
  linearWhiteSlot.linearColorSpace = true;
  linearWhiteSlot.pendingPixels = {255u, 255u, 255u, 255u};
  if (!uploadPendingTexture(device, whiteSlot, "decal_white_1x1") ||
      !uploadPendingTexture(device, flatNormalSlot, "decal_flat_normal_1x1") ||
      !uploadPendingTexture(device, linearWhiteSlot, "decal_linear_white_1x1")) {
    return false;
  }

  const auto cubeVerts = atlantis::renderer::projectedDecalCubeVertices();
  const auto cubeIndices = atlantis::renderer::projectedDecalCubeIndices();
  auto vb = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Vertex,
      .sizeBytes = sizeof(cubeVerts),
      .debugName = ATL_DEBUG_NAME("decal_cube_vb"),
  });
  auto ib = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Index,
      .sizeBytes = sizeof(cubeIndices),
      .indexType = atlantis::rhi::IndexType::Uint16,
      .debugName = ATL_DEBUG_NAME("decal_cube_ib"),
  });
  if (vb.isErr() || ib.isErr()) return false;
  std::memcpy(vb.value()->mappedData(), cubeVerts.data(), sizeof(cubeVerts));
  std::memcpy(ib.value()->mappedData(), cubeIndices.data(), sizeof(cubeIndices));

  whiteTexture_ = std::move(whiteSlot.gpuTexture);
  flatNormalTexture_ = std::move(flatNormalSlot.gpuTexture);
  linearWhiteTexture_ = std::move(linearWhiteSlot.gpuTexture);
  linearSampler_ = std::move(lin.value());
  nearestSampler_ = std::move(near.value());
  cubeVertexBuffer_ = std::move(vb.value());
  cubeIndexBuffer_ = std::move(ib.value());
  return true;
}

bool DecalHost::ensureBaseGpuResources(atlantis::rhi::Device& device) {
  if (copyPipeline_) return true;
  if (!ensureSharedGpuResources(device)) {
    initFailed_ = true;
    return false;
  }

  decalVertexSpirv_ = loadSpirvWords(decalVertexSpirvPath_);
  decalFragmentSpirv_ = loadSpirvWords(decalFragmentSpirvPath_);
  const std::vector<std::uint32_t> copyVert = loadSpirvWords(copyVertexSpirvPath_);
  const std::vector<std::uint32_t> copyFrag = loadSpirvWords(copyFragmentSpirvPath_);
  if (decalVertexSpirv_.empty() || decalFragmentSpirv_.empty() || copyVert.empty() || copyFrag.empty()) {
    ATLANTIS_LOG_WARN("DecalHost: projected_decal or copy SPIR-V missing; projected decals disabled");
    initFailed_ = true;
    return false;
  }

  const atlantis::rhi::VertexInputLayout fullscreenLayout{
      sizeof(float) * 2u, {{0u, 0u, atlantis::rhi::VertexAttributeFormat::Float2}}};
  const std::array<atlantis::rhi::SpecializationConstant, 1> exactLoadSpec{
      atlantis::rhi::SpecializationConstant{.constantId = 0u, .value = 1u}};

  auto copyPipe = device.createPipeline({
      .vertexShader = {copyVert.data(), copyVert.size()},
      .fragmentShader = {copyFrag.data(), copyFrag.size()},
      .vertexInputLayout = fullscreenLayout,
      .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = 0u,
      .sampledTextureBindingCount = 1u,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .fragmentSpecializationConstants = exactLoadSpec,
      .debugName = ATL_DEBUG_NAME("pipeline:projected_decal_copy"),
  });
  auto blendCopyPipe = device.createPipeline({
      .vertexShader = {copyVert.data(), copyVert.size()},
      .fragmentShader = {copyFrag.data(), copyFrag.size()},
      .vertexInputLayout = fullscreenLayout,
      .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
      .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 0u,
      .sampledTextureBindingCount = 1u,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = true,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .fragmentSpecializationConstants = exactLoadSpec,
      .debugName = ATL_DEBUG_NAME("pipeline:projected_decal_blend_copy"),
  });
  if (copyPipe.isErr() || blendCopyPipe.isErr()) {
    initFailed_ = true;
    return false;
  }

  copyPipeline_ = std::move(copyPipe.value());
  blendCopyPipeline_ = std::move(blendCopyPipe.value());
  return true;
}

bool DecalHost::ensurePbrGpuResources(atlantis::rhi::Device& device) {
  if (pbrApplySurfacePipeline_ && pbrApplyShadingPipeline_) return true;
  if (!ensureSharedGpuResources(device)) {
    pbrInitFailed_ = true;
    return false;
  }

  pbrAccumVertexSpirv_ = loadSpirvWords(pbrAccumVertexSpirvPath_);
  pbrAccumFragmentSpirv_ = loadSpirvWords(pbrAccumFragmentSpirvPath_);
  const std::vector<std::uint32_t> fsVert = loadSpirvWords(pbrFullscreenVertexSpirvPath_);
  const std::vector<std::uint32_t> surfaceFrag = loadSpirvWords(pbrApplySurfaceFragmentSpirvPath_);
  const std::vector<std::uint32_t> shadingFrag = loadSpirvWords(pbrApplyShadingFragmentSpirvPath_);
  if (pbrAccumVertexSpirv_.empty() || pbrAccumFragmentSpirv_.empty() || fsVert.empty() || surfaceFrag.empty() ||
      shadingFrag.empty()) {
    ATLANTIS_LOG_WARN("DecalHost: deferred PBR decal SPIR-V missing; Deferred PBR decals disabled");
    pbrInitFailed_ = true;
    return false;
  }

  const atlantis::rhi::VertexInputLayout fullscreenLayout{
      sizeof(float) * 2u, {{0u, 0u, atlantis::rhi::VertexAttributeFormat::Float2}}};
  auto surfPipe = device.createPipeline({
      .vertexShader = {fsVert.data(), fsVert.size()},
      .fragmentShader = {surfaceFrag.data(), surfaceFrag.size()},
      .vertexInputLayout = fullscreenLayout,
      .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = 0u,
      .sampledTextureBindingCount = 1u,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .colorBlendMode = atlantis::rhi::ColorBlendMode::PremultipliedAlphaRgbOnly,
      .debugName = ATL_DEBUG_NAME("pipeline:deferred_pbr_decal_apply_surface"),
  });
  auto shadPipe = device.createPipeline({
      .vertexShader = {fsVert.data(), fsVert.size()},
      .fragmentShader = {shadingFrag.data(), shadingFrag.size()},
      .vertexInputLayout = fullscreenLayout,
      .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = 0u,
      .sampledTextureBindingCount = 3u,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .colorBlendMode = atlantis::rhi::ColorBlendMode::Disabled,
      .debugName = ATL_DEBUG_NAME("pipeline:deferred_pbr_decal_apply_shading"),
  });
  if (surfPipe.isErr() || shadPipe.isErr()) {
    pbrInitFailed_ = true;
    return false;
  }

  pbrApplySurfacePipeline_ = std::move(surfPipe.value());
  pbrApplyShadingPipeline_ = std::move(shadPipe.value());
  return true;
}

bool DecalHost::ensurePbrAccumPool(atlantis::rhi::Device& device, std::size_t batchCount) {
  const std::size_t target = std::max<std::size_t>(batchCount, 1u);
  while (pbrAccumPipelines_.size() < target) {
    auto pipe = device.createPipeline({
        .vertexShader = {pbrAccumVertexSpirv_.data(), pbrAccumVertexSpirv_.size()},
        .fragmentShader = {pbrAccumFragmentSpirv_.data(), pbrAccumFragmentSpirv_.size()},
        .vertexInputLayout = atlantis::renderer::projectedDecalVertexInputLayout(),
        .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = sizeof(atlantis::renderer::ProjectedDecalPushConstants),
        .sampledTextureBindingCount = 6u,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = false,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .colorBlendMode = atlantis::rhi::ColorBlendMode::PremultipliedAlpha,
        .cullMode = atlantis::rhi::CullMode::Front,
        .colorAttachmentLayout = atlantis::rhi::ColorAttachmentLayout::ThreeHdr,
        .hasVertexStorageBuffer = true,
        .fragmentStorageBufferCount = 1u,
        .debugName = ATL_DEBUG_NAME("pipeline:deferred_pbr_decal_accum"),
    });
    if (pipe.isErr()) return false;
    pbrAccumPipelines_.push_back(std::move(pipe.value()));
  }
  return true;
}

bool DecalHost::ensurePbrTargets(atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent, bool needThirdTarget) {
  const bool extentChanged = pbrTargetExtent_.width != extent.width || pbrTargetExtent_.height != extent.height;
  if (extentChanged) {
    if (pbrDbufTargets_[0] || pbrDbufTargets_[1] || pbrDbufTargets_[2]) {
      static_cast<void>(device.waitIdle());
      for (auto& t : pbrDbufTargets_) t.reset();
    }
    pbrTargetExtent_ = extent;
  }
  const std::size_t count = needThirdTarget ? 3u : 2u;
  [[maybe_unused]] constexpr std::array<const char*, 3> kNames{"pbr_decal_dbuf_0", "pbr_decal_dbuf_1", "pbr_decal_dbuf_2"};
  for (std::size_t i = 0; i < count; ++i) {
    if (pbrDbufTargets_[i]) continue;
    auto hdr = device.createHdrColorTarget({
        .extent = extent,
        .format = atlantis::rhi::HdrFormat::Rgba16Float,
        .debugName = ATL_DEBUG_NAME(kNames[i]),
    });
    if (hdr.isErr()) return false;
    pbrDbufTargets_[i] = std::move(hdr.value());
  }
  return true;
}

bool DecalHost::ensurePbrInstanceBuffer(atlantis::rhi::Device& device, std::size_t recordCount) {
  const std::size_t requiredBytes =
      std::max<std::size_t>(recordCount, 64u) * sizeof(atlantis::renderer::PbrDecalGpuRecord);
  if (pbrInstanceBuffer_ && pbrInstanceBuffer_->sizeBytes() >= requiredBytes) return true;
  if (pbrInstanceBuffer_) static_cast<void>(device.waitIdle());
  std::size_t cap =
      pbrInstanceBuffer_ ? pbrInstanceBuffer_->sizeBytes() : (64u * sizeof(atlantis::renderer::PbrDecalGpuRecord));
  while (cap < requiredBytes) cap *= 2u;
  auto buf = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Storage,
      .sizeBytes = cap,
      .debugName = ATL_DEBUG_NAME("deferred_pbr_decal_instances"),
  });
  if (buf.isErr()) return false;
  pbrInstanceBuffer_ = std::move(buf.value());
  return true;
}

bool DecalHost::ensurePipelinePools(atlantis::rhi::Device& device, std::size_t alphaCount, std::size_t additiveCount) {
  const auto grow = [&](std::vector<std::unique_ptr<atlantis::rhi::Pipeline>>& pool, std::size_t needed,
                        atlantis::rhi::ColorBlendMode mode, const char* debugName) -> bool {
    (void)debugName;
    const std::size_t target = std::max<std::size_t>(needed, 1u);
    while (pool.size() < target) {
      auto pipe = device.createPipeline({
          .vertexShader = {decalVertexSpirv_.data(), decalVertexSpirv_.size()},
          .fragmentShader = {decalFragmentSpirv_.data(), decalFragmentSpirv_.size()},
          .vertexInputLayout = atlantis::renderer::projectedDecalVertexInputLayout(),
          .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
          .pushConstantSizeBytes = sizeof(atlantis::renderer::ProjectedDecalPushConstants),
          .sampledTextureBindingCount = 2u,
          .hasCameraUniformBinding = true,
          .hasDepthAttachment = false,
          .depthWriteEnabled = false,
          .depthTestEnabled = false,
          .colorBlendMode = mode,
          .cullMode = atlantis::rhi::CullMode::Front,
          .hasVertexStorageBuffer = true,
          .fragmentStorageBufferCount = 1u,
          .debugName = ATL_DEBUG_NAME(debugName),
      });
      if (pipe.isErr()) return false;
      pool.push_back(std::move(pipe.value()));
    }
    return true;
  };
  return grow(alphaPipelines_, alphaCount, atlantis::rhi::ColorBlendMode::AlphaBlend, "pipeline:projected_decal_alpha") &&
         grow(additivePipelines_, additiveCount, atlantis::rhi::ColorBlendMode::Additive,
              "pipeline:projected_decal_additive");
}

bool DecalHost::ensureTargets(atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent,
                              bool needBlendContinuation) {
  const bool extentChanged = targetExtent_.width != extent.width || targetExtent_.height != extent.height;
  if (extentChanged) {
    if (decalHdrTarget_ || blendContinuationTarget_) {
      static_cast<void>(device.waitIdle());
      decalHdrTarget_.reset();
      blendContinuationTarget_.reset();
    }
    targetExtent_ = extent;
  }
  if (!decalHdrTarget_) {
    auto hdr = device.createHdrColorTarget({
        .extent = extent,
        .format = atlantis::rhi::HdrFormat::Rgba16Float,
        .debugName = ATL_DEBUG_NAME("projected_decal_hdr"),
    });
    if (hdr.isErr()) return false;
    decalHdrTarget_ = std::move(hdr.value());
  }
  if (needBlendContinuation && !blendContinuationTarget_) {
    auto cont = device.createHdrColorTarget({
        .extent = extent,
        .format = atlantis::rhi::HdrFormat::Rgba16Float,
        .debugName = ATL_DEBUG_NAME("projected_decal_blend_hdr"),
    });
    if (cont.isErr()) return false;
    blendContinuationTarget_ = std::move(cont.value());
  }
  return true;
}

bool DecalHost::ensureInstanceBuffer(atlantis::rhi::Device& device, std::size_t recordCount) {
  const std::size_t requiredBytes = std::max<std::size_t>(recordCount, 64u) * sizeof(atlantis::renderer::DecalGpuRecord);
  if (instanceBuffer_ && instanceBuffer_->sizeBytes() >= requiredBytes) return true;
  if (instanceBuffer_) static_cast<void>(device.waitIdle());
  std::size_t cap = instanceBuffer_ ? instanceBuffer_->sizeBytes() : (64u * sizeof(atlantis::renderer::DecalGpuRecord));
  while (cap < requiredBytes) cap *= 2u;
  auto buf = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Storage,
      .sizeBytes = cap,
      .debugName = ATL_DEBUG_NAME("projected_decal_instances"),
  });
  if (buf.isErr()) return false;
  instanceBuffer_ = std::move(buf.value());
  return true;
}

std::optional<atlantis::renderer::ProjectedDecalsInput> DecalHost::prepareForFrame(
    atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent, const std::array<float, 16>& cameraView,
    const std::array<float, 16>& cameraProjection, const std::optional<std::array<float, 16>>& primaryFrustumClip,
    bool needBlendContinuation, atlantis::rhi::HdrColorTarget* externalTransientHdr) {
  if (commands_.empty() || initFailed_ || extent.width == 0u || extent.height == 0u) return std::nullopt;

  const PreparedDecalCpuData cpu = buildPreparedBatches(primaryFrustumClip);
  if (cpu.records.empty() || cpu.batches.empty()) return std::nullopt;

  if (!retiredTextures_.empty()) {
    static_cast<void>(device.waitIdle());
    retiredTextures_.clear();
  }

  if (!ensureBaseGpuResources(device)) return std::nullopt;

  for (TextureSlot& slot : textureSlots_) {
    if (slot.occupied && !slot.pendingPixels.empty()) {
      if (!uploadPendingTexture(device, slot, "decal_texture")) {
        ATLANTIS_LOG_WARN("DecalHost: failed uploading decal texture");
        return std::nullopt;
      }
    }
  }

  std::size_t alphaBatches = 0u;
  std::size_t additiveBatches = 0u;
  for (const PreparedDecalBatchPlan& b : cpu.batches) {
    if (b.blendMode == atlantis::renderer::DecalBlendMode::Additive) ++additiveBatches;
    else ++alphaBatches;
  }
  if (!ensurePipelinePools(device, alphaBatches, additiveBatches) ||
      (externalTransientHdr == nullptr && !ensureTargets(device, extent, needBlendContinuation)) ||
      !ensureInstanceBuffer(device, cpu.records.size())) {
    return std::nullopt;
  }

  std::memcpy(instanceBuffer_->mappedData(), cpu.records.data(),
              cpu.records.size() * sizeof(atlantis::renderer::DecalGpuRecord));

  scratchBatches_.clear();
  scratchBatches_.reserve(cpu.batches.size());
  std::size_t alphaCursor = 0u;
  std::size_t additiveCursor = 0u;
  for (const PreparedDecalBatchPlan& plan : cpu.batches) {
    const atlantis::rhi::SampledTexture* tex = whiteTexture_.get();
    const atlantis::rhi::Sampler* samp = linearSampler_.get();
    if (plan.textureHandle != 0u && isValidTextureHandle(plan.textureHandle)) {
      const TextureSlot& slot = textureSlots_[handleIndex(plan.textureHandle) - 1u];
      if (slot.gpuTexture) {
        tex = slot.gpuTexture.get();
        samp = slot.nearestFilter ? nearestSampler_.get() : linearSampler_.get();
      }
    }
    atlantis::rhi::Pipeline* pipe = (plan.blendMode == atlantis::renderer::DecalBlendMode::Additive)
                                        ? additivePipelines_[additiveCursor++].get()
                                        : alphaPipelines_[alphaCursor++].get();
    scratchBatches_.push_back(atlantis::renderer::ProjectedDecalBatch{
        .firstInstance = plan.firstInstance,
        .instanceCount = plan.instanceCount,
        .blendMode = plan.blendMode,
        .texture = tex,
        .sampler = samp,
        .pipeline = pipe,
    });
  }

  atlantis::rhi::HdrColorTarget* hdrPtr = externalTransientHdr != nullptr ? externalTransientHdr : decalHdrTarget_.get();
  atlantis::rhi::HdrColorTarget* contPtr =
      needBlendContinuation ? (externalTransientHdr != nullptr ? externalTransientHdr : blendContinuationTarget_.get())
                            : nullptr;
  return atlantis::renderer::ProjectedDecalsInput{
      .hdrTarget = *hdrPtr,
      .blendContinuation = contPtr,
      .copyPipeline = *copyPipeline_,
      .blendCopyPipeline = needBlendContinuation ? blendCopyPipeline_.get() : nullptr,
      .alphaPipeline = *alphaPipelines_[0],
      .additivePipeline = *additivePipelines_[0],
      .depthSampler = *nearestSampler_,
      .defaultWhiteTexture = *whiteTexture_,
      .defaultSampler = *linearSampler_,
      .cubeVertexBuffer = *cubeVertexBuffer_,
      .cubeIndexBuffer = *cubeIndexBuffer_,
      .instanceStorageBuffer = *instanceBuffer_,
      .pushConstants =
          atlantis::renderer::ProjectedDecalPushConstants{
              .inverseRelativeProjection = atlantis::renderer::inverseRelativeProjection(cameraView, cameraProjection),
              .inverseExtent = {1.0f / static_cast<float>(extent.width), 1.0f / static_cast<float>(extent.height)},
              .firstInstance = 0u,
              .flags = 0u,
          },
      .batches = scratchBatches_,
  };
}

std::optional<atlantis::renderer::DeferredPbrDecalsInput> DecalHost::prepareDeferredPbrForFrame(
    atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent, const std::array<float, 16>& cameraView,
    const std::array<float, 16>& cameraProjection, const std::optional<std::array<float, 16>>& primaryFrustumClip,
    atlantis::rhi::HdrColorTarget* externalThirdTarget) {
  if (pbrCommands_.empty() || pbrInitFailed_ || extent.width == 0u || extent.height == 0u) return std::nullopt;

  const PreparedPbrDecalCpuData cpu = buildPreparedPbrBatches(primaryFrustumClip);
  if (cpu.records.empty() || cpu.batches.empty()) return std::nullopt;

  if (!retiredTextures_.empty()) {
    static_cast<void>(device.waitIdle());
    retiredTextures_.clear();
  }

  if (!ensurePbrGpuResources(device)) return std::nullopt;

  for (TextureSlot& slot : textureSlots_) {
    if (slot.occupied && !slot.pendingPixels.empty()) {
      if (!uploadPendingTexture(device, slot, "decal_texture")) {
        ATLANTIS_LOG_WARN("DecalHost: failed uploading PBR decal texture");
        return std::nullopt;
      }
    }
  }

  const bool needThird = (externalThirdTarget == nullptr);
  if (!ensurePbrAccumPool(device, cpu.batches.size()) || !ensurePbrTargets(device, extent, needThird) ||
      !ensurePbrInstanceBuffer(device, cpu.records.size())) {
    return std::nullopt;
  }

  std::memcpy(pbrInstanceBuffer_->mappedData(), cpu.records.data(),
              cpu.records.size() * sizeof(atlantis::renderer::PbrDecalGpuRecord));

  auto resolveSlot = [&](std::uint32_t handle, const atlantis::rhi::SampledTexture* fallback,
                         const atlantis::rhi::SampledTexture*& outTex, const atlantis::rhi::Sampler*& outSmp) {
    outTex = fallback;
    outSmp = linearSampler_.get();
    if (handle != 0u && isValidTextureHandle(handle)) {
      const TextureSlot& slot = textureSlots_[handleIndex(handle) - 1u];
      if (slot.gpuTexture) {
        outTex = slot.gpuTexture.get();
        outSmp = slot.nearestFilter ? nearestSampler_.get() : linearSampler_.get();
      }
    }
  };

  scratchPbrBatches_.clear();
  scratchPbrBatches_.reserve(cpu.batches.size());
  for (std::size_t i = 0; i < cpu.batches.size(); ++i) {
    const PreparedPbrDecalBatchPlan& plan = cpu.batches[i];
    atlantis::renderer::DeferredPbrDecalBatch b{};
    b.firstInstance = plan.firstInstance;
    b.instanceCount = plan.instanceCount;
    resolveSlot(plan.albedoTextureHandle, whiteTexture_.get(), b.albedoTexture, b.albedoSampler);
    resolveSlot(plan.normalTextureHandle, flatNormalTexture_.get(), b.normalTexture, b.normalSampler);
    resolveSlot(plan.armTextureHandle, linearWhiteTexture_.get(), b.armTexture, b.armSampler);
    b.pipeline = pbrAccumPipelines_[i].get();
    scratchPbrBatches_.push_back(b);
  }

  return atlantis::renderer::DeferredPbrDecalsInput{
      .dbufferTargets = {pbrDbufTargets_[0].get(), pbrDbufTargets_[1].get(),
                         externalThirdTarget != nullptr ? externalThirdTarget : pbrDbufTargets_[2].get()},
      .accumPipeline = *pbrAccumPipelines_[0],
      .applySurfacePipeline = *pbrApplySurfacePipeline_,
      .applyShadingPipeline = *pbrApplyShadingPipeline_,
      .gbufferSampler = *nearestSampler_,
      .defaultWhiteTexture = *whiteTexture_,
      .defaultFlatNormalTexture = *flatNormalTexture_,
      .defaultLinearWhiteTexture = *linearWhiteTexture_,
      .defaultSampler = *linearSampler_,
      .cubeVertexBuffer = *cubeVertexBuffer_,
      .cubeIndexBuffer = *cubeIndexBuffer_,
      .instanceStorageBuffer = *pbrInstanceBuffer_,
      .pushConstants =
          atlantis::renderer::ProjectedDecalPushConstants{
              .inverseRelativeProjection = atlantis::renderer::inverseRelativeProjection(cameraView, cameraProjection),
              .inverseExtent = {1.0f / static_cast<float>(extent.width), 1.0f / static_cast<float>(extent.height)},
              .firstInstance = 0u,
              .flags = 0u,
          },
      .batches = scratchPbrBatches_,
  };
}

void DecalHost::releaseGpuResources(atlantis::rhi::Device* device) noexcept {
  if (device != nullptr) static_cast<void>(device->waitIdle());
  for (auto& t : pbrDbufTargets_) t.reset();
  pbrTargetExtent_ = {};
  pbrApplyShadingPipeline_.reset();
  pbrApplySurfacePipeline_.reset();
  pbrAccumPipelines_.clear();
  pbrInstanceBuffer_.reset();
  pbrAccumVertexSpirv_.clear();
  pbrAccumFragmentSpirv_.clear();
  blendContinuationTarget_.reset();
  decalHdrTarget_.reset();
  targetExtent_ = {};
  additivePipelines_.clear();
  alphaPipelines_.clear();
  blendCopyPipeline_.reset();
  copyPipeline_.reset();
  instanceBuffer_.reset();
  cubeIndexBuffer_.reset();
  cubeVertexBuffer_.reset();
  retiredTextures_.clear();
  for (TextureSlot& slot : textureSlots_) {
    slot.gpuTexture.reset();
    slot.pendingPixels.clear();
    slot.occupied = false;
  }
  nearestSampler_.reset();
  linearSampler_.reset();
  linearWhiteTexture_.reset();
  flatNormalTexture_.reset();
  whiteTexture_.reset();
  decalVertexSpirv_.clear();
  decalFragmentSpirv_.clear();
  clearDecals();
  clearPbrDecals();
  initFailed_ = false;
  pbrInitFailed_ = false;
}

}  // namespace atlantis::runtime

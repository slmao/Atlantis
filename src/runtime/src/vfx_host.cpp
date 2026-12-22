#include <atlantis/runtime/vfx_host.h>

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

// Conservative sphere-vs-frustum clip test in Vulkan [0, 1] Z clip space (column-major clip matrix).
[[nodiscard]] bool particleIntersectsFrustum(const std::array<float, 16>& clip,
                                             const std::array<float, 3>& center, float radius) noexcept {
  const float x = center[0];
  const float y = center[1];
  const float z = center[2];
  // Extract the 6 frustum planes from column-major clip matrix M:
  // row r is (M[r], M[4+r], M[8+r], M[12+r]).
  const auto planeOk = [&](float a, float b, float c, float d) noexcept -> bool {
    const float len = std::sqrt(a * a + b * b + c * c);
    if (len <= 1e-8f) return true;
    return (a * x + b * y + c * z + d) >= -radius * len;
  };
  const float r0[4]{clip[0], clip[4], clip[8], clip[12]};
  const float r1[4]{clip[1], clip[5], clip[9], clip[13]};
  const float r2[4]{clip[2], clip[6], clip[10], clip[14]};
  const float r3[4]{clip[3], clip[7], clip[11], clip[15]};

  if (!planeOk(r3[0] + r0[0], r3[1] + r0[1], r3[2] + r0[2], r3[3] + r0[3])) return false;  // Left
  if (!planeOk(r3[0] - r0[0], r3[1] - r0[1], r3[2] - r0[2], r3[3] - r0[3])) return false;  // Right
  if (!planeOk(r3[0] + r1[0], r3[1] + r1[1], r3[2] + r1[2], r3[3] + r1[3])) return false;  // Bottom
  if (!planeOk(r3[0] - r1[0], r3[1] - r1[1], r3[2] - r1[2], r3[3] - r1[3])) return false;  // Top
  if (!planeOk(r2[0], r2[1], r2[2], r2[3])) return false;                                  // Near (z >= 0)
  if (!planeOk(r3[0] - r2[0], r3[1] - r2[1], r3[2] - r2[2], r3[3] - r2[3])) return false;  // Far (z <= w)
  return true;
}

[[nodiscard]] renderer::VfxParticleInstance packParticleInstance(const VfxSnapshotParticle& p) noexcept {
  renderer::VfxParticleInstance inst{};
  inst.centerWidth = {p.center[0], p.center[1], p.center[2], p.width};
  if (p.renderMode == asset_system::VfxRenderMode::StretchedBillboard) {
    inst.axisOrAngleHeight = {p.velocity[0], p.velocity[1], p.velocity[2], p.height};
  } else {
    inst.axisOrAngleHeight = {p.rotation, 0.0f, 0.0f, p.height};
  }
  inst.rgbAlpha = {p.rgb[0], p.rgb[1], p.rgb[2], p.alpha};
  inst.uvRect = p.uvRect;
  return inst;
}

}  // namespace

void VfxHost::setShaderPaths(std::string vertexSpirvPath, std::string fragmentSpirvPath) {
  vertexSpirvPath_ = std::move(vertexSpirvPath);
  fragmentSpirvPath_ = std::move(fragmentSpirvPath);
  initFailed_ = false;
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

bool VfxHost::releaseProgram(std::uint32_t handle) noexcept {
  if (!isValidProgramHandle(handle)) return false;
  evaluator_.invalidateProgram(handle);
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
  if (handle == 0U) return true;  // 0 = built-in 1x1 white
  const std::uint32_t idx = handleIndex(handle);
  const std::uint32_t gen = handleGeneration(handle);
  if (idx >= kMaxTextures || gen == 0U) return false;
  const auto& slot = textureSlots_[idx];
  return slot.occupied && slot.generation == gen;
}

void VfxHost::setSceneGeneration(std::uint64_t sceneGeneration) noexcept {
  evaluator_.setSceneGeneration(sceneGeneration);
  lastVisibleParticles_ = 0U;
  lastCulledParticles_ = 0U;
  lastBlendRuns_ = 0U;
  lastAdditiveBatches_ = 0U;
  lastUploadedBytes_ = 0U;
}

void VfxHost::clearInstances() noexcept {
  evaluator_.clearAll();
  lastVisibleParticles_ = 0U;
  lastCulledParticles_ = 0U;
  lastBlendRuns_ = 0U;
  lastAdditiveBatches_ = 0U;
  lastUploadedBytes_ = 0U;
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
      .visibleParticles = lastVisibleParticles_,
      .culledParticles = lastCulledParticles_,
      .peakLiveParticles = snap.peakLiveParticles,
      .lastBlendRuns = lastBlendRuns_,
      .lastAdditiveBatches = lastAdditiveBatches_,
      .uploadedBytes = lastUploadedBytes_,
      .spawnRejected = snap.spawnRejected,
      .totalTicksStepped = snap.totalTicksStepped,
      .cumulativeParticleTicks = snap.cumulativeParticleTicks,
  };
}

PreparedVfxViewCpu VfxHost::buildPreparedViewCpu(
    const std::array<float, 3>& cameraWorldPosition,
    const std::optional<std::array<float, 16>>& primaryFrustumClip) const {
  PreparedVfxViewCpu out{};
  const auto& snap = evaluator_.snapshot();
  if (snap.particles.empty()) return out;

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
    std::uint32_t instanceOrderId = 0U;
    std::uint32_t emitterIndex = 0U;
    std::uint32_t birthSeq = 0U;
  };

  std::vector<BlendItem> blendItems;
  std::vector<AdditiveItem> additiveItems;
  blendItems.reserve(snap.particles.size());
  additiveItems.reserve(snap.particles.size());

  for (std::size_t i = 0U; i < snap.particles.size(); ++i) {
    const auto& p = snap.particles[i];
    if (p.alpha <= 1e-4f) {
      ++out.culledParticles;
      continue;
    }
    const float boundRadius = 0.5f * std::sqrt(p.width * p.width + p.height * p.height);
    if (primaryFrustumClip.has_value() && !particleIntersectsFrustum(*primaryFrustumClip, p.center, boundRadius)) {
      ++out.culledParticles;
      continue;
    }

    const std::uint32_t texHandle =
        (p.textureSlotIndex != 0U && isValidTextureHandle(p.textureSlotIndex)) ? p.textureSlotIndex : 0U;

    if (p.blendMode == asset_system::VfxBlendMode::PremultipliedAlpha) {
      const float dx = p.center[0] - cameraWorldPosition[0];
      const float dy = p.center[1] - cameraWorldPosition[1];
      const float dz = p.center[2] - cameraWorldPosition[2];
      blendItems.push_back(BlendItem{
          .snapIndex = i,
          .distSq = dx * dx + dy * dy + dz * dz,
          .instanceOrderId = p.instanceOrderId,
          .emitterIndex = p.emitterIndex,
          .birthSeq = p.birthSeq,
      });
    } else {
      additiveItems.push_back(AdditiveItem{
          .snapIndex = i,
          .textureHandle = texHandle,
          .renderMode = static_cast<std::uint32_t>(p.renderMode),
          .proceduralShape = static_cast<std::uint32_t>(p.proceduralShape),
          .instanceOrderId = p.instanceOrderId,
          .emitterIndex = p.emitterIndex,
          .birthSeq = p.birthSeq,
      });
    }
  }

  // Deterministic back-to-front sort for PremultipliedAlpha particles; tie-break by (instanceOrderId, emitterIndex, birthSeq).
  std::stable_sort(blendItems.begin(), blendItems.end(), [](const BlendItem& a, const BlendItem& b) {
    if (a.distSq != b.distSq) return a.distSq > b.distSq;
    return std::tie(a.instanceOrderId, a.emitterIndex, a.birthSeq) <
           std::tie(b.instanceOrderId, b.emitterIndex, b.birthSeq);
  });

  // Deterministic state sort for Additive particles (groups identical pipeline/texture/mode/shape into single draws).
  std::stable_sort(additiveItems.begin(), additiveItems.end(), [](const AdditiveItem& a, const AdditiveItem& b) {
    return std::tie(a.textureHandle, a.renderMode, a.proceduralShape, a.instanceOrderId, a.emitterIndex, a.birthSeq) <
           std::tie(b.textureHandle, b.renderMode, b.proceduralShape, b.instanceOrderId, b.emitterIndex, b.birthSeq);
  });

  out.visibleParticles = static_cast<std::uint32_t>(blendItems.size() + additiveItems.size());
  out.instances.reserve(out.visibleParticles);
  out.blendEntries.reserve(blendItems.size());

  // Slice 0: contiguous back-to-front Blend instances.
  for (const auto& b : blendItems) {
    const auto& p = snap.particles[b.snapIndex];
    const std::uint32_t idx = static_cast<std::uint32_t>(out.instances.size());
    out.instances.push_back(packParticleInstance(p));
    const std::uint32_t texHandle =
        (p.textureSlotIndex != 0U && isValidTextureHandle(p.textureSlotIndex)) ? p.textureSlotIndex : 0U;
    out.blendEntries.push_back(PreparedVfxBlendEntry{
        .sortDistanceSq = b.distSq,
        .instanceIndex = idx,
        .renderMode = static_cast<std::uint32_t>(p.renderMode),
        .proceduralShape = static_cast<std::uint32_t>(p.proceduralShape),
        .textureHandle = texHandle,
    });
  }

  // Slice 1: contiguous state-sorted Additive instances & coalesced batches.
  for (const auto& a : additiveItems) {
    const auto& p = snap.particles[a.snapIndex];
    const std::uint32_t idx = static_cast<std::uint32_t>(out.instances.size());
    out.instances.push_back(packParticleInstance(p));
    if (!out.additiveBatches.empty() && out.additiveBatches.back().textureHandle == a.textureHandle &&
        out.additiveBatches.back().renderMode == a.renderMode &&
        out.additiveBatches.back().proceduralShape == a.proceduralShape) {
      ++out.additiveBatches.back().instanceCount;
    } else {
      out.additiveBatches.push_back(PreparedVfxAdditivePlan{
          .firstInstance = idx,
          .instanceCount = 1U,
          .renderMode = a.renderMode,
          .proceduralShape = a.proceduralShape,
          .textureHandle = a.textureHandle,
      });
    }
  }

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

  // Built-in 1x1 white RGBA8 sRGB texture for procedural / untextured sprites.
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

bool VfxHost::ensurePipelinePools(rhi::Device& device, std::size_t blendCount, std::size_t additiveCount) {
  const auto createPipe = [&](rhi::ColorBlendMode blendMode, const char* name) -> std::unique_ptr<rhi::Pipeline> {
    auto p = device.createPipeline({
        .vertexShader = {vertexSpirv_.data(), vertexSpirv_.size()},
        .fragmentShader = {fragmentSpirv_.data(), fragmentSpirv_.size()},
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
        .debugName = name,
    });
    return p.isOk() ? std::move(p.value()) : nullptr;
  };

  while (blendPipelines_.size() < std::max<std::size_t>(1U, blendCount)) {
    auto p = createPipe(rhi::ColorBlendMode::PremultipliedAlpha, "vfx_particle_pma");
    if (!p) return false;
    blendPipelines_.push_back(std::move(p));
  }
  while (additivePipelines_.size() < std::max<std::size_t>(1U, additiveCount)) {
    auto p = createPipe(rhi::ColorBlendMode::Additive, "vfx_particle_additive");
    if (!p) return false;
    additivePipelines_.push_back(std::move(p));
  }
  return true;
}

bool VfxHost::ensureInstanceBuffer(rhi::Device& device, std::size_t instanceCount) {
  const std::size_t neededBytes = instanceCount * sizeof(renderer::VfxParticleInstance);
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

std::optional<renderer::VfxRenderInput> VfxHost::prepareForFrame(
    rhi::Device& device, const std::array<float, 3>& cameraWorldPosition,
    const std::optional<std::array<float, 16>>& primaryFrustumClip) {
  ATL_PROFILE_SCOPE("VfxHost::prepareForFrame");
  if (!retiredTextures_.empty()) {
    static_cast<void>(device.waitIdle());
    retiredTextures_.clear();
  }

  if (evaluator_.snapshot().particles.empty()) {
    lastVisibleParticles_ = 0U;
    lastCulledParticles_ = 0U;
    lastBlendRuns_ = 0U;
    lastAdditiveBatches_ = 0U;
    lastUploadedBytes_ = 0U;
    return std::nullopt;
  }

  const PreparedVfxViewCpu cpu = buildPreparedViewCpu(cameraWorldPosition, primaryFrustumClip);
  lastVisibleParticles_ = cpu.visibleParticles;
  lastCulledParticles_ = cpu.culledParticles;
  if (cpu.instances.empty()) {
    lastBlendRuns_ = 0U;
    lastAdditiveBatches_ = 0U;
    lastUploadedBytes_ = 0U;
    return std::nullopt;
  }

  if (!ensureBaseGpuResources(device)) return std::nullopt;
  if (!ensureInstanceBuffer(device, cpu.instances.size())) return std::nullopt;

  // Map distinct texture handles per blend mode to distinct pipeline/descriptor-set slots within the frame.
  std::unordered_map<std::uint32_t, std::size_t> blendPipeSlot;
  std::unordered_map<std::uint32_t, std::size_t> addPipeSlot;
  for (const auto& b : cpu.blendEntries) {
    if (!blendPipeSlot.contains(b.textureHandle)) {
      const std::size_t slot = blendPipeSlot.size();
      blendPipeSlot.emplace(b.textureHandle, slot);
    }
  }
  for (const auto& a : cpu.additiveBatches) {
    if (!addPipeSlot.contains(a.textureHandle)) {
      const std::size_t slot = addPipeSlot.size();
      addPipeSlot.emplace(a.textureHandle, slot);
    }
  }
  if (!ensurePipelinePools(device, blendPipeSlot.size(), addPipeSlot.size())) return std::nullopt;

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

  const std::size_t uploadBytes = cpu.instances.size() * sizeof(renderer::VfxParticleInstance);
  std::memcpy(instanceBuffer_->mappedData(), cpu.instances.data(), uploadBytes);
  lastUploadedBytes_ = static_cast<std::uint32_t>(uploadBytes);

  scratchBlendRefs_.clear();
  scratchBlendRefs_.reserve(cpu.blendEntries.size());
  for (const auto& b : cpu.blendEntries) {
    const rhi::SampledTexture* tex = nullptr;
    const rhi::Sampler* samp = nullptr;
    resolveTexture(b.textureHandle, tex, samp);
    scratchBlendRefs_.push_back(renderer::VfxBlendParticleRef{
        .sortDistanceSq = b.sortDistanceSq,
        .instanceIndex = b.instanceIndex,
        .renderMode = b.renderMode,
        .proceduralShape = b.proceduralShape,
        .pipeline = blendPipelines_[blendPipeSlot[b.textureHandle]].get(),
        .texture = tex,
        .sampler = samp,
    });
  }

  scratchAdditiveBatches_.clear();
  scratchAdditiveBatches_.reserve(cpu.additiveBatches.size());
  for (const auto& a : cpu.additiveBatches) {
    const rhi::SampledTexture* tex = nullptr;
    const rhi::Sampler* samp = nullptr;
    resolveTexture(a.textureHandle, tex, samp);
    scratchAdditiveBatches_.push_back(renderer::VfxAdditiveBatch{
        .firstInstance = a.firstInstance,
        .instanceCount = a.instanceCount,
        .renderMode = a.renderMode,
        .proceduralShape = a.proceduralShape,
        .pipeline = additivePipelines_[addPipeSlot[a.textureHandle]].get(),
        .texture = tex,
        .sampler = samp,
    });
  }

  lastBlendRuns_ = static_cast<std::uint32_t>(scratchBlendRefs_.empty() ? 0U : 1U);
  for (std::size_t i = 1U; i < scratchBlendRefs_.size(); ++i) {
    const auto& prev = scratchBlendRefs_[i - 1U];
    const auto& cur = scratchBlendRefs_[i];
    if (prev.pipeline != cur.pipeline || prev.texture != cur.texture || prev.sampler != cur.sampler ||
        prev.renderMode != cur.renderMode || prev.proceduralShape != cur.proceduralShape) {
      ++lastBlendRuns_;
    }
  }
  lastAdditiveBatches_ = static_cast<std::uint32_t>(scratchAdditiveBatches_.size());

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
  };
}

void VfxHost::releaseGpuResources(rhi::Device* device) noexcept {
  if (device != nullptr) {
    static_cast<void>(device->waitIdle());
  }
  blendPipelines_.clear();
  additivePipelines_.clear();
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
  initFailed_ = false;
}

}  // namespace atlantis::runtime
